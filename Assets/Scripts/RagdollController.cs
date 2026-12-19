using Unity.Netcode;
using UnityEngine;

namespace SyncRush
{
    /// <summary>
    /// Knocks the owning player down into a ragdoll on a strong enough hazard hit, then gets them
    /// back up (GDD §5.2). Hazards opt in by passing ragdoll: true to
    /// <see cref="SyncRushPlayerController.Knockback"/>; Shove and the Slingshot launch never do.
    ///
    /// Standing → Ragdolled → GettingUp → Standing.
    /// - Ragdolled: the YBot model is detached from the player (otherwise moving the root would drag the
    ///   simulated bones along) and the controller moves the root onto the hips every tick, so camera,
    ///   rope, death zones and checkpoints follow the body. No input; further hits are ignored.
    /// - Gets up once the body has settled and the down time has passed (longer for harder hits), or at
    ///   the hard cap: the root is placed standing over the hips, the model re-attached, and the bones
    ///   blend from the sprawled pose into the animation (<see cref="BeginGetUp"/>; swap that for
    ///   Mixamo "Getting Up" clips later).
    /// - <see cref="EndNow"/> (respawn, race reset) ends it instantly with no blend.
    ///
    /// Networking: the owner decides every transition and replicates the state + hit velocity
    /// (<see cref="DownNetState"/>). <see cref="IsDown"/> works on every peer, so a teammate's leash, Tow
    /// and Slingshot can react to it. Remotes mirror the owner's transitions with the same visuals
    /// (<see cref="EnterRagdoll"/>, <see cref="StartGetUpBlend"/>): purely cosmetic, nothing reads the
    /// remote ragdoll's position. Limb flailing is random per peer. Not yet: pulling the remote body
    /// toward the owner's (Phase 3 step 2), so on big hits it can land somewhere else.
    /// </summary>
    [DefaultExecutionOrder(100)] // LateUpdate after the Animator and the controller's Model placement
    public class RagdollController : NetworkBehaviour
    {
        private enum State : byte { Standing, Ragdolled, GettingUp }

        /// <summary>Replicated knockdown state: written by the owner, mirrored by remotes.</summary>
        public struct DownNetState : INetworkSerializeByMemcpy, System.IEquatable<DownNetState>
        {
            public byte State;          // a RagdollController.State
            public byte Count;          // +1 per knockdown, so back-to-back knockdowns never look identical
            public Vector3 HitVelocity; // the raw hit (Launch applies the boost), valid from Ragdolled on

            public bool Equals(DownNetState other)
                => State == other.State && Count == other.Count && HitVelocity == other.HitVelocity;
            public override bool Equals(object obj) => obj is DownNetState other && Equals(other);
            public override int GetHashCode() => System.HashCode.Combine(State, Count, HitVelocity);
        }

        [Tooltip("A ragdoll-enabled hit must be at least this fast (m/s, full hit velocity) to knock the player down. " +
                 "Slower hits are a plain knockback.")]
        [SerializeField] private float _minRagdollSpeed = 8f;

        [Header("Down time")]
        [Tooltip("Hit speed (m/s) that gets the shortest down time. Pendulum and spinner hits start around 20.")]
        [SerializeField] private float _lightHitSpeed = 20f;

        [Tooltip("Hit speed (m/s) that gets the longest down time.")]
        [SerializeField] private float _heavyHitSpeed = 40f;

        [Tooltip("Minimum seconds down after a light hit.")]
        [SerializeField] private float _minDownTime = 1.5f;

        [Tooltip("Minimum seconds down after a heavy hit.")]
        [SerializeField] private float _maxDownTime = 2.5f;

        [Tooltip("Always get up after this many seconds, settled or not.")]
        [SerializeField] private float _downTimeCap = 4f;

        [Tooltip("The body counts as settled once the hips move slower than this (m/s)...")]
        [SerializeField] private float _settledSpeed = 2f;

        [Tooltip("...for this many seconds in a row.")]
        [SerializeField] private float _settledTime = 0.2f;

        [Header("Being pulled (Pull rescue, PlayerTether)")]
        [Tooltip("While a partner pulls you, stay down until the pull ends (arrival or release) instead of getting up " +
                 "on the normal timer. Untick to go back to the normal timer (trial, 2026-12-18).")]
        [SerializeField] private bool _stayDownWhilePulled = true;

        [Tooltip("Safety cap while being pulled: get up after this many seconds down regardless (e.g. a body snagged on a wall).")]
        [SerializeField] private float _pulledDownTimeCap = 8f;

        [Header("Getting up")]
        [Tooltip("Seconds to blend from the sprawled pose to the standing animation.")]
        [SerializeField] private float _getUpBlendTime = 0.4f;

        [Tooltip("How far below the hips (m) to look for a floor to stand on when getting up.")]
        [SerializeField] private float _groundSearchDistance = 6f;

        [Header("Remote ragdoll (another player's body, as seen on this screen)")]
        [Tooltip("How hard the remote body's hips are pulled toward where the owner's body really is " +
                 "(per second: gap × this = correction speed). Higher = tighter but more 'on a string'.")]
        [SerializeField] private float _remotePullStrength = 8f;

        [Tooltip("Cap on the pull's correction speed (m/s), so a big gap can't fling the body.")]
        [SerializeField] private float _remoteMaxPullSpeed = 60f;

        [Tooltip("If the remote body ends up farther than this (m) from the owner's, move it there in one jump.")]
        [SerializeField] private float _remoteTeleportDistance = 8f;

        [Header("Debug")]
        [Tooltip("TEMP (Pull testing, 2026-12-18): every knockdown lasts at least this many seconds (also lifts " +
                 "the cap to match). 0 = off, normal timers. Remove with F7.")]
        [SerializeField] private float _debugDownTimeOverride = 6f;

        [Tooltip("Log knockdowns and get-ups (Phase 2 testing).")]
        [SerializeField] private bool _debugLog = true;

        private SyncRushPlayerController _controller;
        private RagdollRig _rig;
        private Transform _model;          // YBot's parent ("Model")
        private Transform _ybot;           // the rig's transform
        private Vector3 _ybotLocalPosition;
        private Quaternion _ybotLocalRotation;

        private State _state;
        private float _downTimer;
        private float _requiredDownTime;
        private float _settledTimer;
        private Vector3 _hitVelocity;
        private byte _knockdownCount; // owner: knockdowns so far; remote: the last one played
        private bool _pulledThisTick; // owner: set by ApplyPull (PlayerTether runs first), read + cleared in FixedUpdate

        // Remote pull: the root (moved by the network transform) is the owner's hips while ragdolled.
        private Vector3 _remoteRootLast;
        private Vector3 _remoteRootVelocity;

        // Get-up blend: the sprawled pose captured just before re-attaching.
        private Transform[] _bones;
        private Quaternion[] _sprawlLocalRotations;
        private Vector3 _sprawlHipsPosition;
        private Quaternion _sprawlHipsRotation;
        private float _blendTimer;

        private readonly RaycastHit[] _groundHits = new RaycastHit[16];

        // Knockdown state + hit, written by the owner, read by every peer.
        private readonly NetworkVariable<DownNetState> _downNet =
            new(default, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Owner);

        private bool IsRemote => IsSpawned && !IsOwner;

        /// <summary>
        /// True while ragdolled or getting up: hits are ignored, input is off, no Slingshot/Tow/Shove, and
        /// can't be targeted by them. Works on every peer (replicated from the owner).
        /// </summary>
        public bool IsDown => IsRemote ? _downNet.Value.State != (byte)State.Standing : _state != State.Standing;

        /// <summary>True if <paramref name="player"/> (any component on a player) is knocked down.</summary>
        public static bool IsPlayerDown(Component player)
            => player != null && player.TryGetComponent(out RagdollController r) && r.IsDown;

        /// <summary>
        /// True while the body is a limp ragdoll (flying or lying), not while getting up. Works on every peer
        /// (replicated from the owner). Pull (Recover) targets only these.
        /// </summary>
        public bool IsRagdolledAnyPeer
            => IsRemote ? _downNet.Value.State == (byte)State.Ragdolled : _state == State.Ragdolled;

        /// <summary>True if <paramref name="player"/> (any component on a player) is a limp ragdoll, on any peer.</summary>
        public static bool IsPlayerRagdolled(Component player)
            => player != null && player.TryGetComponent(out RagdollController r) && r.IsRagdolledAnyPeer;

        /// <summary>True while the body is a ragdoll: the controller follows <see cref="HipsPosition"/> instead of moving.</summary>
        public bool IsRagdolled => _state == State.Ragdolled;

        public Vector3 HipsPosition => _rig.Hips.position;

        private void Awake()
        {
            _controller = GetComponent<SyncRushPlayerController>();
            _rig = GetComponentInChildren<RagdollRig>(true);
            if (_rig == null)
            {
                Debug.LogError($"[Ragdoll] {name}: no RagdollRig under the player. Run Sync Rush → Rebuild Player Ragdoll.");
                enabled = false;
                return;
            }

            _ybot = _rig.transform;
            _model = _ybot.parent;
            _ybotLocalPosition = _ybot.localPosition;
            _ybotLocalRotation = _ybot.localRotation;

            // Every transform under the model except the model root itself (restored separately on re-attach).
            var all = _ybot.GetComponentsInChildren<Transform>(true);
            _bones = new Transform[all.Length - 1];
            System.Array.Copy(all, 1, _bones, 0, _bones.Length);
            _sprawlLocalRotations = new Quaternion[_bones.Length];
        }

        public override void OnNetworkSpawn()
        {
            if (!IsOwner)
            {
                _knockdownCount = _downNet.Value.Count; // don't replay a knockdown from before we joined
                _downNet.OnValueChanged += OnDownNetChanged;
            }
        }

        public override void OnNetworkDespawn()
        {
            _downNet.OnValueChanged -= OnDownNetChanged;
        }

        private void OnDownNetChanged(DownNetState previous, DownNetState next) => SyncRemote();

        /// <summary>
        /// Remotes only: bring the local visuals in line with the owner's replicated state. Runs on every
        /// change AND every frame, so a missed or merged change can't leave the body stuck as a ragdoll
        /// (2026-12-18: the host's model stayed lost below the map on the client after a fall).
        /// </summary>
        private void SyncRemote()
        {
            if (!IsRemote || !enabled) return;
            DownNetState net = _downNet.Value;

            switch ((State)net.State)
            {
                case State.Ragdolled:
                    if (net.Count == _knockdownCount) return; // already playing this knockdown
                    // A new knockdown. If we somehow never stood up from the last one, drop that body first.
                    if (_state == State.Ragdolled) Reattach();
                    _knockdownCount = net.Count;
                    EnterRagdoll(net.HitVelocity);
                    if (_debugLog) Debug.Log($"[Ragdoll] {name} (remote): ragdolled #{net.Count}, hit {net.HitVelocity.magnitude:F1} m/s");
                    break;

                case State.GettingUp:
                    if (_state != State.Ragdolled) return; // blending already, or missed the knockdown
                    StartGetUpBlend();
                    if (_debugLog) Debug.Log($"[Ragdoll] {name} (remote): getting up");
                    break;

                case State.Standing:
                    // From GettingUp: let the local blend finish on its own (it started a little later than
                    // the owner's, cutting it would pop). From Ragdolled (respawn while down): snap upright.
                    if (_state != State.Ragdolled) return;
                    Reattach();
                    SetState(State.Standing);
                    if (_debugLog) Debug.Log($"[Ragdoll] {name} (remote): knockdown ended early (teleport)");
                    break;
            }
        }

        /// <summary>
        /// Called by the owner's Knockback for a ragdoll-enabled hit. Returns true if the hit knocked
        /// the player down (fast enough and not already down); the caller then skips the plain knockback.
        /// </summary>
        public bool TryGoDown(Vector3 hitVelocity, Object source)
        {
            if (!enabled || IsDown) return false;

            float speed = hitVelocity.magnitude;
            if (speed < _minRagdollSpeed)
            {
                if (_debugLog)
                    Debug.Log($"[Ragdoll] {name}: hit by '{SourceName(source)}' at {speed:F1} m/s, " +
                              $"under {_minRagdollSpeed:F1}: plain knockback");
                return false;
            }

            float severity = Mathf.InverseLerp(_lightHitSpeed, _heavyHitSpeed, speed);
            _requiredDownTime = Mathf.Lerp(_minDownTime, _maxDownTime, severity);
            if (_debugDownTimeOverride > 0f) _requiredDownTime = Mathf.Max(_requiredDownTime, _debugDownTimeOverride);
            _downTimer = 0f;
            _settledTimer = 0f;
            _knockdownCount++;
            EnterRagdoll(hitVelocity);

            if (_debugLog)
                Debug.Log($"[Ragdoll] {name}: KNOCKED DOWN by '{SourceName(source)}' at {speed:F1} m/s, " +
                          $"down at least {_requiredDownTime:F1} s");
            return true;
        }

        /// <summary>Ends a knockdown instantly with no blend (respawn, race reset). Safe to call when standing.</summary>
        public void EndNow()
        {
            if (_state == State.Standing) return;
            if (_state == State.Ragdolled) Reattach();
            SetState(State.Standing);
            if (_debugLog) Debug.Log($"[Ragdoll] {name}: knockdown ended early (teleport)");
        }

        // ── TEMP DEBUG: F7 knocks the local player down where they stand (a light hit backwards), so the
        // get-up can be watched without a hazard throwing the player into a death zone. Remove with F8/F9.
        [Tooltip("F7 debug knockdown: hit speed backwards (m/s) and upward pop (m/s).")]
        [SerializeField] private float _debugHitSpeed = 10f;
        [SerializeField] private float _debugHitLift = 4f;

        private void Update()
        {
            SyncRemote();      // no-op on the owner
            TrackRemoteRoot(); // no-op on the owner

            if (_controller == null || !_controller.IsOwner) return;
            if (UnityEngine.InputSystem.Keyboard.current?.f7Key.wasPressedThisFrame != true) return;
            Vector3 hit = -transform.forward * _debugHitSpeed + Vector3.up * _debugHitLift;
            _controller.Knockback(hit, 0f, this, ragdoll: true);
        }

        /// <summary>
        /// Visuals of going down, shared by the owner and remotes: detach the model, ragdoll it, launch it.
        /// Sets the state (the owner also replicates it with the hit).
        /// </summary>
        private void EnterRagdoll(Vector3 hitVelocity)
        {
            _hitVelocity = hitVelocity;
            SetState(State.Ragdolled);
            _remoteRootLast = transform.position;
            _remoteRootVelocity = Vector3.zero;

            // Detach so the root can follow the hips without dragging the simulated bones (on remotes the
            // root is moved by the network transform, same problem). Keep it in the player's scene
            // (DontDestroyOnLoad for network players) so a scene load can't strand it.
            _ybot.SetParent(null, true);
            if (_ybot.gameObject.scene != gameObject.scene)
                UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(_ybot.gameObject, gameObject.scene);

            // The player's capsule (layer Player) and the bones (PlayerRagdoll) don't collide: Physics settings matrix.
            _rig.SetRagdolled(true);
            _rig.Launch(hitVelocity);
        }

        /// <summary>
        /// Remotes, while ragdolled: steer the hips toward the root, which the network transform keeps on the
        /// owner's hips. Hips only, so the limbs still flop on their joints. Visual only.
        /// </summary>
        private void PullRemoteBody()
        {
            Rigidbody hips = _rig.Hips;
            Vector3 gap = transform.position - hips.position;

            if (gap.sqrMagnitude > _remoteTeleportDistance * _remoteTeleportDistance)
            {
                // Safety net (snagged on something only this screen sees, etc.): move the whole body over,
                // pose and speed kept. Physics picks up the transform move before the next step.
                _ybot.position += gap;
                if (_debugLog) Debug.Log($"[Ragdoll] {name} (remote): too far ({gap.magnitude:F1} m), teleported");
                return;
            }

            Vector3 correction = Vector3.ClampMagnitude(gap * _remotePullStrength, _remoteMaxPullSpeed);
            hips.linearVelocity = _remoteRootVelocity + correction;
        }

        // The network transform moves the root per frame, not per physics step, so measure its speed here.
        private void TrackRemoteRoot()
        {
            if (_state != State.Ragdolled || !IsRemote || Time.deltaTime <= 0f) return;
            Vector3 position = transform.position;
            Vector3 velocity = (position - _remoteRootLast) / Time.deltaTime;
            _remoteRootLast = position;
            // Smooth out frame-to-frame jitter in the replicated position.
            _remoteRootVelocity = Vector3.Lerp(_remoteRootVelocity, velocity, 1f - Mathf.Exp(-15f * Time.deltaTime));
        }

        private void FixedUpdate()
        {
            if (_state != State.Ragdolled) return;
            if (IsRemote)
            {
                PullRemoteBody(); // the owner decides when to get up; remotes only follow
                return;
            }

            _downTimer += Time.fixedDeltaTime;

            bool pulled = _pulledThisTick;
            _pulledThisTick = false;
            if (pulled && _stayDownWhilePulled)
            {
                // Being reeled in: stay down until the pull ends; a fresh settle is needed after it.
                _settledTimer = 0f;
                if (_downTimer >= _pulledDownTimeCap) BeginGetUp();
                return;
            }

            _settledTimer = _rig.Hips.linearVelocity.magnitude < _settledSpeed ? _settledTimer + Time.fixedDeltaTime : 0f;

            bool settled = _settledTimer >= _settledTime;
            if ((_downTimer >= _requiredDownTime && settled) || _downTimer >= Mathf.Max(_downTimeCap, _requiredDownTime))
                BeginGetUp();
        }

        /// <summary>
        /// Owner, while ragdolled and a partner is pulling (called each physics tick by PlayerTether, before this
        /// component's FixedUpdate). Catch: any velocity carrying the body away from <paramref name="target"/> is
        /// removed, so the rope stops the flight. Reel: speeds the body toward the target up to
        /// <paramref name="reelSpeed"/>, easing off over the last few metres before <paramref name="arriveDistance"/>.
        /// The same velocity change goes to every bone, so the limbs keep flailing.
        /// </summary>
        public void ApplyPull(Vector3 target, float reelSpeed, float reelAccel, float arriveDistance)
        {
            if (_state != State.Ragdolled) return;
            _pulledThisTick = true;

            Rigidbody hips = _rig.Hips;
            Vector3 to = target - hips.position;
            float distance = to.magnitude;
            if (distance < 0.01f) return;
            Vector3 dir = to / distance;

            Vector3 velocity = hips.linearVelocity;
            Vector3 delta = Vector3.zero;

            float away = Vector3.Dot(velocity, -dir);
            if (away > 0f) delta += dir * away; // catch

            // Ease to 30% over the last metres, not to zero, so friction can't stall it just short of arriving.
            const float easeDistance = 6f;
            float want = reelSpeed * Mathf.Lerp(0.3f, 1f, Mathf.InverseLerp(arriveDistance, arriveDistance + easeDistance, distance));
            float along = Vector3.Dot(velocity + delta, dir);
            if (along < want) delta += dir * Mathf.Min(want - along, reelAccel * Time.fixedDeltaTime);

            if (delta != Vector3.zero) _rig.AddVelocity(delta);
        }

        /// <summary>
        /// Stands the player up over the hips and starts the pose blend. Kept in one place so it can be
        /// swapped for Mixamo "Getting Up" clips later.
        /// </summary>
        private void BeginGetUp()
        {
            Vector3 hips = _rig.Hips.position;
            bool onGround = FindGround(hips, out Vector3 ground);
            // The model is still detached, so moving the root doesn't disturb the sprawl captured below.
            _controller.StandUpAt(onGround ? _controller.RootPositionStandingOn(ground) : hips);

            StartGetUpBlend();

            if (_debugLog)
                Debug.Log($"[Ragdoll] {name}: getting up after {_downTimer:F1} s" +
                          (onGround ? "" : " (no floor under the hips, standing up in the air)"));
        }

        /// <summary>
        /// Visuals of starting to get up, shared by the owner and remotes: capture the sprawl, re-attach
        /// the model, start the pose blend (<see cref="LateUpdate"/>).
        /// </summary>
        private void StartGetUpBlend()
        {
            // Capture the sprawl before the animator takes the bones back.
            for (int i = 0; i < _bones.Length; i++) _sprawlLocalRotations[i] = _bones[i].localRotation;
            _sprawlHipsPosition = _rig.Hips.position;
            _sprawlHipsRotation = _rig.Hips.rotation;

            Reattach();
            _blendTimer = 0f;
            SetState(State.GettingUp);
        }

        // Local state on every peer; only the owner replicates it.
        private void SetState(State state)
        {
            _state = state;
            if (!IsSpawned || !IsOwner) return;
            var net = new DownNetState { State = (byte)state, Count = _knockdownCount, HitVelocity = _hitVelocity };
            if (!_downNet.Value.Equals(net)) _downNet.Value = net;
        }

        private void Reattach()
        {
            _rig.SetRagdolled(false);
            _ybot.SetParent(_model, false);
            _ybot.localPosition = _ybotLocalPosition;
            _ybot.localRotation = _ybotLocalRotation;
        }

        private void LateUpdate()
        {
            if (_state != State.GettingUp) return;

            _blendTimer += Time.deltaTime;
            float t = _getUpBlendTime > 0f ? Mathf.Clamp01(_blendTimer / _getUpBlendTime) : 1f;
            if (t >= 1f)
            {
                SetState(State.Standing);
                return;
            }

            // The animator has just written the standing pose; pull each bone back toward the sprawl.
            float w = 1f - Mathf.SmoothStep(0f, 1f, t);
            for (int i = 0; i < _bones.Length; i++)
                _bones[i].localRotation = Quaternion.Slerp(_bones[i].localRotation, _sprawlLocalRotations[i], w);
            Transform hipsT = _rig.Hips.transform;
            hipsT.SetPositionAndRotation(
                Vector3.Lerp(hipsT.position, _sprawlHipsPosition, w),
                Quaternion.Slerp(hipsT.rotation, _sprawlHipsRotation, w));
        }

        private bool FindGround(Vector3 from, out Vector3 point)
        {
            int count = Physics.RaycastNonAlloc(from + Vector3.up * 0.5f, Vector3.down, _groundHits,
                                                _groundSearchDistance + 0.5f, ~0, QueryTriggerInteraction.Ignore);
            float best = float.MaxValue;
            point = default;
            for (int i = 0; i < count; i++)
            {
                var hit = _groundHits[i];
                // Skip this player's own capsule and bones.
                if (hit.collider.transform.IsChildOf(transform) || hit.collider.transform.IsChildOf(_ybot)) continue;
                if (hit.distance < best)
                {
                    best = hit.distance;
                    point = hit.point;
                }
            }
            return best < float.MaxValue;
        }

        private void OnGUI()
        {
            // Own player only: remotes mirror the state too, so a downed teammate would show the label on our screen.
            if (_state == State.Standing || IsRemote) return;
            var style = new GUIStyle(GUI.skin.label)
            {
                fontSize = 40,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter,
            };
            style.normal.textColor = new Color(1f, 0.35f, 0.25f);
            GUI.Label(new Rect(0f, Screen.height * 0.25f, Screen.width, 60f), "KNOCKED DOWN", style);
        }

        public override void OnDestroy()
        {
            // A detached model isn't under the player any more, so it wouldn't be destroyed with it.
            if (_ybot != null && _ybot.parent == null) Destroy(_ybot.gameObject);
            base.OnDestroy();
        }

        private static string SourceName(Object source) => source != null ? source.name : "unknown";
    }
}
