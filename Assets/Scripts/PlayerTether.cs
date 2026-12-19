using System.Collections;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

namespace SyncRush
{
    /// <summary>
    /// The Sync Tether: Slingshot and Tow (GDD §5.3, M1).
    ///
    /// Tow: hold Tow (RMB) to hook your partner (teammates only) within max rope length. While held,
    /// the leader runs at _towLeaderSpeedMultiplier, and the towed player's own machine adds a
    /// pull of up to _towSpeedFraction of the leader's speed, steering along the path the leader
    /// ran (breadcrumbs) rather than straight at them. No pull inside _towSlackLength; snaps past
    /// _towBreakLength. Only the leader's state and speed replicate. Each player still moves only
    /// themselves.
    ///
    /// Hold Tether near another player to anchor to them: the anchor is locked in place and
    /// tension builds with the partner's distance (0→1 over 1.2 s with the rope fully out at
    /// 36 m — 3x the GDD's 12 m, tuned for this game's scale). Release to fire: the partner is launched along the rope toward the anchor at
    /// lerp(12, 40) m/s (GDD: 6–22, scaled up for the 5 m-tall player). Past max length tension just caps and the rope strains — no yank.
    ///
    /// Not a physics joint. The anchor owns the contract (GDD §7.3) and replicates it as state
    /// (NetworkVariables, read by every peer to draw the rope) plus one discrete event: the
    /// launch RPC to the partner's owner, who applies it to their own owner-simulated movement.
    ///
    /// Targets the player you're looking at (within _aimAngle of screen centre), falling back to
    /// the nearest player in range. While idle, the owner sees a range preview: a thin line to that
    /// player plus their distance over their head (green in range, grey if still too far).
    /// Ropes (RopeVisual, simulated, visual only): teammates are always roped together in the game
    /// scene (GDD Idle state), and Slingshot/Tow between them pull that same rope taut. Past
    /// _leashLength the partner rope is a leash (heavy drag): moving away from your partner is
    /// slowed and the partner is dragged after you. See UpdatePartnerPull. A Slingshot
    /// on a rival gets its own rope while anchored.
    ///
    /// Final stretch (GDD §5.6): once RaceStateMachine.RopesCut, every rope snaps on every peer
    /// (RopeVisual.Snap, plus _snapSound), any Slingshot or Tow in progress ends without firing,
    /// no new move can start, and the leash and Tow pull are off. Shove (PlayerShove) takes over LMB.
    ///
    /// Pull (GDD §5.3 Recover, a rescue: decided 2026-12-18): hold Tow (RMB) while your partner is a
    /// ragdoll (flying or lying) within max rope length. The puller is rooted; ends on release, when
    /// the partner stops being a ragdoll (gets up, respawns), when the puller goes down, or past
    /// _towBreakLength. Like Tow, only the puller's state replicates; the downed player's own
    /// machine will move its own ragdoll (Phase 5 step 5b). RMB is Pull when the partner is
    /// ragdolled, Tow otherwise.
    ///
    /// A player can be in only one rope at a time: nobody can hook a player who is anchoring,
    /// towing, pulling, or already on someone else's rope.
    /// </summary>
    [RequireComponent(typeof(SyncRushPlayerController))]
    public class PlayerTether : NetworkBehaviour
    {
        public enum TetherState : byte { Idle, Anchored, Towing, Pulling }

        [Header("Slingshot (GDD §5.3)")]
        [SerializeField] private float _maxRopeLength = 36f;

        [Tooltip("Seconds for tension to fill from 0 to 1 with the rope fully stretched.")]
        [SerializeField] private float _tensionTime = 1.2f;

        // GDD says 6–22 m/s with 12 m rope, for a human-sized character. The player here is 5 m
        // tall (2.5x), so those read as barely a nudge; speeds and lift are scaled up to match.
        [SerializeField] private float _minLaunchSpeed = 12f;
        [SerializeField] private float _maxLaunchSpeed = 40f;

        [Tooltip("Extra upward speed so the partner leaves the ground — launch velocity only holds while airborne.")]
        [SerializeField] private float _launchLift = 14f;

        [Tooltip("Seconds the launched partner passes through the anchor's body. The launch aims straight " +
                 "at the anchor, so without this the partner is stopped dead against them.")]
        [SerializeField] private float _passThroughTime = 1f;

        [Tooltip("Releasing below this tension cancels without firing or starting the cooldown.")]
        [SerializeField] private float _minReleaseTension = 0.1f;

        [Tooltip("Seconds before the same partner can be slingshot again (GDD: 6 s per pair).")]
        [SerializeField] private float _cooldown = 6f;

        // Slingshotting a rival mostly helps them, so its real use is sabotage (launching them into
        // a hazard). The longer cooldown stops that being repeated on the same rival. 12 s still
        // felt abusable in playtest (2026-10-12), so 15 s.
        [Tooltip("Seconds before the same rival (not your teammate) can be slingshot again.")]
        [SerializeField] private float _rivalCooldown = 15f;

        [Header("Tow (GDD §5.3)")]
        [Tooltip("No pull while the towed player is closer than this. Pull ramps up from here to max rope length.")]
        [SerializeField] private float _towSlackLength = 10f;

        // Full pull well before max rope length: ramping all the way to 36 m meant the pull faded
        // as the partner closed in, which felt like a weak rubber band (playtest 2026-10-12).
        [Tooltip("Distance at which the pull reaches full strength. It holds there until the rope snaps.")]
        [SerializeField] private float _towFullPullLength = 20f;

        // Above 1 so a partner who isn't moving (stunned, just respawned) is still dragged along, and
        // a running partner closes fast. 0.6, then 1.1, both felt weak in playtests (2026-10-12).
        [Tooltip("Pull speed at full stretch, as a fraction of the leader's current speed.")]
        [SerializeField] private float _towSpeedFraction = 1.5f;

        [Tooltip("The tow snaps if the players get further apart than this.")]
        [SerializeField] private float _towBreakLength = 54f;

        [Tooltip("Leader's run/sprint speed multiplier while towing: the cost of pulling someone.")]
        [SerializeField] private float _towLeaderSpeedMultiplier = 0.85f;

        [Tooltip("Metres between recorded points of the leader's path, which the towed player is pulled along.")]
        [SerializeField] private float _trailSpacing = 1f;

        [Tooltip("A path point counts as reached within this horizontal distance.")]
        [SerializeField] private float _trailReachRadius = 2f;

        [Header("Pull (rescue a ragdolled partner, GDD §5.3 Recover)")]
        // 15 felt "really strong" in the first test (2026-12-18).
        [Tooltip("Speed (m/s) the pulled body is reeled in toward the puller.")]
        [SerializeField] private float _pullReelSpeed = 9f;

        [Tooltip("How fast (m/s²) the reel reaches full speed. High = the rope grabs hard.")]
        [SerializeField] private float _pullReelAccel = 60f;

        [Tooltip("The body is reeled toward a point this high (m) above the puller's rope point, so it arcs over " +
                 "bumps and edges instead of snagging.")]
        [SerializeField] private float _pullAimHeight = 2f;

        [Tooltip("The pull ends once the body is this close (m) to the puller.")]
        [SerializeField] private float _pullArriveDistance = 6f;

        [Header("Leash: heavy drag between teammates")]
        [Tooltip("Teammates further apart than this are on the leash. Separate from slingshot range " +
                 "(_maxRopeLength) so the two can be tuned independently.")]
        [SerializeField] private float _leashLength = 36f;

        [Tooltip("Speed kept when moving away from your partner past the leash (0.5 = half speed). " +
                 "Moving toward them or sideways is unaffected.")]
        [Range(0f, 1f)]
        [SerializeField] private float _leashAwaySpeedFactor = 0.5f;

        [Tooltip("Metres past the leash length over which the slowdown and drag ramp in, so it isn't a wall.")]
        [SerializeField] private float _leashRampDistance = 4f;

        [Tooltip("When your partner moves away past the leash, you're dragged after them at this " +
                 "fraction of their speed away from you.")]
        [SerializeField] private float _leashDragFactor = 1f;

        [Tooltip("Seconds the leash is off after either teammate respawns or teleports, so nobody is yanked.")]
        [SerializeField] private float _leashRespawnGrace = 3f;

        [Header("Targeting (GDD §5.4)")]
        [Tooltip("Degrees from the centre of the camera view within which a player counts as aimed at. " +
                 "With nobody aimed at, the nearest player in range is picked.")]
        [SerializeField] private float _aimAngle = 25f;

        [Header("Rope Visual (greybox)")]
        [Tooltip("Optional. Needs a vertex-colour shader (e.g. Sprites/Default) for the tension tint to show.")]
        [SerializeField] private Material _ropeMaterial;
        [SerializeField] private Color _slackColor = Color.black;
        [SerializeField] private Color _tautColor = Color.red;
        [SerializeField] private float _ropeWidth = 0.2f;

        [Tooltip("Rope width at the snap point, as a fraction of normal width. Past max length the rope stays " +
                 "rigidly straight and thins toward this, like rope stretched to its limit.")]
        [SerializeField] private float _snapWidthFactor = 0.6f;

        [Tooltip("Points in the simulated rope. More = smoother, slightly more cost.")]
        [SerializeField] private int _ropeSegments = 24;

        [Tooltip("Colour the rope darkens toward as it nears the snap point.")]
        [SerializeField] private Color _snapColor = new(0.35f, 0f, 0f);

        [Tooltip("Played at the middle of each rope as it snaps at the final stretch (TEMP placeholder SFX).")]
        [SerializeField] private AudioClip _snapSound;

        [Range(0f, 1f)]
        [SerializeField] private float _snapVolume = 1f;

        // Owner-written contract state; every peer reads it to draw the rope.
        private readonly NetworkVariable<TetherState> _state =
            new(TetherState.Idle, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Owner);
        private readonly NetworkVariable<ulong> _partnerId =
            new(0, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Owner);
        private readonly NetworkVariable<float> _tension =
            new(0f, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Owner);
        // Tow leader's measured horizontal speed; the towed player's pull is a fraction of it.
        private readonly NetworkVariable<float> _leaderSpeed =
            new(0f, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Owner);

        private static readonly List<PlayerTether> Spawned = new();
        private const int MaxTrailPoints = 128;

        private SyncRushPlayerController _controller;
        private RagdollController _ragdoll;
        private NetworkPlayer _player;
        private CharacterController _cc;
        private Transform _visual;
        // Owner only: who a Slingshot press would pick right now (in range only), marked over their head.
        private PlayerTether _previewTarget;
        private RopeVisual _partnerRope; // drawn by the lower-id teammate of each pair
        private RopeVisual _rivalRope;   // this player's Slingshot on a non-teammate
        // Last rival the rival rope was drawn to, and its tension, so it can still snap after the
        // contract has ended (the Idle state may replicate before the race state does).
        private PlayerTether _rivalRopeTarget;
        private float _rivalRopeTension;
        // Mostly 2D: a fully 3D one-shot at the rope's middle was near silent at rope distances.
        private AudioSource _snapAudio;

        // Owner only: partner NetworkObjectId → Time.time when they can be slingshot again.
        private readonly Dictionary<ulong, float> _nextAllowedTime = new();

        // Owner of a towed player: the leader's path as seen locally, oldest point first.
        private readonly Queue<Vector3> _trail = new();
        private Vector3 _lastTrailPoint;
        private Vector3 _leaderRunDir; // horizontal, from the last two path points; zero until known

        // Owner: partner tracking for the leash (velocity estimated from replicated positions, no extra traffic).
        private bool _hasMateTracking;
        private Vector3 _lastMatePos;
        private Vector3 _lastMyPos;
        private Vector3 _mateVelocity;
        private float _leashGraceTimer;

        public TetherState State => _state.Value;

        /// <summary>Rope attach point: capsule centre, on the interpolated visual so it moves smoothly.</summary>
        private Vector3 AttachPoint =>
            (_visual != null ? _visual.position : transform.position) + transform.rotation * _cc.center;

        private void Awake()
        {
            _controller = GetComponent<SyncRushPlayerController>();
            _ragdoll = GetComponent<RagdollController>();
            _player = GetComponent<NetworkPlayer>();
            _cc = GetComponent<CharacterController>();
            _visual = transform.Find("Model");

            Material ropeMaterial = _ropeMaterial != null ? _ropeMaterial : new Material(Shader.Find("Sprites/Default"));
            _partnerRope = RopeVisual.Create(transform, "PartnerRope", ropeMaterial, _ropeSegments);
            _rivalRope   = RopeVisual.Create(transform, "RivalRope", ropeMaterial, _ropeSegments);

            _snapAudio = gameObject.AddComponent<AudioSource>();
            _snapAudio.playOnAwake = false;
            _snapAudio.spatialBlend = 0.3f;
        }

        public override void OnNetworkSpawn()
        {
            Spawned.Add(this);
            if (!IsOwner || _controller.InputReader == null) return;

            _controller.InputReader.OnTetherPressed  += BeginAnchor;
            _controller.InputReader.OnTetherReleased += Release;
            _controller.InputReader.OnTowPressed     += BeginTow;
            _controller.InputReader.OnTowReleased    += ReleaseTow;
        }

        public override void OnNetworkDespawn()
        {
            Spawned.Remove(this);
            if (!IsOwner || _controller.InputReader == null) return;

            _controller.InputReader.OnTetherPressed  -= BeginAnchor;
            _controller.InputReader.OnTetherReleased -= Release;
            _controller.InputReader.OnTowPressed     -= BeginTow;
            _controller.InputReader.OnTowReleased    -= ReleaseTow;
            _controller.InputLocked = false;
            _controller.SpeedMultiplier = 1f;
            _controller.TowVelocity = Vector3.zero;
            _controller.LeashAwayDir = Vector3.zero;
        }

        // ── Owner: contract ───────────────────────────────────────────────────

        private bool CanStartContract =>
            _state.Value == TetherState.Idle && FindHolder() == null && !RopesCut && !IsDown
            && gameObject.scene.name == LobbyManager.GameSceneName;

        /// <summary>Knocked down (ragdolled or getting up), replicated: true on every peer.</summary>
        private bool IsDown => RagdollController.IsPlayerDown(this);

        /// <summary>Final stretch or later: all ropes are cut (GDD §5.6).</summary>
        private static bool RopesCut => RaceStateMachine.Instance != null && RaceStateMachine.Instance.RopesCut;

        private void BeginAnchor()
        {
            if (!CanStartContract) return;

            PlayerTether partner = FindTarget(_maxRopeLength);
            if (partner == null) return;

            _partnerId.Value = partner.NetworkObjectId;
            _tension.Value = 0f;
            _state.Value = TetherState.Anchored;
            _controller.InputLocked = true;
        }

        private void Release()
        {
            if (_state.Value != TetherState.Anchored) return;

            float tension = _tension.Value;
            PlayerTether partner = ResolvePartner();
            EndContract();
            if (partner == null || tension < _minReleaseTension) return;

            Vector3 dir = (AttachPoint - partner.AttachPoint).normalized;
            float speed = Mathf.Lerp(_minLaunchSpeed, _maxLaunchSpeed, tension);
            partner.SlingshotRpc(dir * speed + Vector3.up * _launchLift, NetworkObjectId);
            _nextAllowedTime[partner.NetworkObjectId] = Time.time + CooldownFor(partner);
        }

        private void BeginTow()
        {
            if (!CanStartContract) return;

            // RMB on a ragdolled partner is Pull (decided 2026-11-28); otherwise Tow.
            PlayerTether downed = FindPullTarget(_maxRopeLength);
            if (downed != null)
            {
                BeginPull(downed);
                return;
            }

            // Partner only; never aimed: the player you tow is usually behind you.
            PlayerTether partner = FindTowTarget(_maxRopeLength);
            if (partner == null) return;

            _partnerId.Value = partner.NetworkObjectId;
            _tension.Value = 0f;
            _leaderSpeed.Value = 0f;
            _state.Value = TetherState.Towing;
            _controller.SpeedMultiplier = _towLeaderSpeedMultiplier;
        }

        /// <summary>Pull (rescue): hook a ragdolled partner. The puller is rooted until it ends.</summary>
        private void BeginPull(PlayerTether partner)
        {
            _partnerId.Value = partner.NetworkObjectId;
            _tension.Value = 1f; // rope drawn taut
            _leaderSpeed.Value = 0f;
            _state.Value = TetherState.Pulling;
            _controller.InputLocked = true;
        }

        private void ReleaseTow()
        {
            if (_state.Value == TetherState.Towing || _state.Value == TetherState.Pulling) EndContract();
        }

        private void EndContract()
        {
            _state.Value = TetherState.Idle;
            _tension.Value = 0f;
            _leaderSpeed.Value = 0f;
            _controller.InputLocked = false;
            _controller.SpeedMultiplier = 1f;
        }

        private void Update()
        {
            // Target marker: who a press would pick right now. Nothing out of range, so the screen stays
            // clean (user, 2026-10-30). BeginAnchor re-picks on press.
            _previewTarget = null;
            if (!IsOwner || !IsSpawned || !CanStartContract) return;

            _previewTarget = FindTarget(_maxRopeLength);
        }

        private void FixedUpdate()
        {
            if (!IsOwner || !IsSpawned) return;

            UpdatePartnerPull();
            if (_state.Value == TetherState.Idle) return;

            if (RopesCut)
            {
                EndContract(); // the rope snapped: an anchored Slingshot doesn't fire
                return;
            }

            PlayerTether partner = ResolvePartner();
            if (partner == null)
            {
                EndContract(); // partner left the session
                return;
            }

            float distance = Vector3.Distance(AttachPoint, partner.AttachPoint);

            if (_state.Value == TetherState.Pulling)
            {
                // Ends once the partner has arrived, is no longer a limp ragdoll (getting up, respawned), if
                // the puller goes down, or if the rope would snap.
                if (distance <= _pullArriveDistance || IsDown || !RagdollController.IsPlayerRagdolled(partner)
                    || distance > _towBreakLength)
                    EndContract();
                return;
            }

            // Either end knocked down: a held Slingshot ends without firing, a Tow ends.
            if (IsDown || partner.IsDown)
            {
                EndContract();
                return;
            }
            if (_state.Value == TetherState.Anchored)
            {
                float stretch = Mathf.Clamp01(distance / _maxRopeLength);
                _tension.Value = Mathf.MoveTowards(_tension.Value, stretch, Time.fixedDeltaTime / _tensionTime);
                return;
            }

            // Towing. Also snaps when either player respawns far away.
            if (distance > _towBreakLength)
            {
                EndContract();
                return;
            }
            _tension.Value = TowPull(distance); // drives the rope's sag and tint like slingshot tension
            _leaderSpeed.Value = _controller.HorizontalSpeed;
        }

        /// <summary>0 inside slack length, rising to 1 at _towFullPullLength, and held at 1 until the rope snaps.</summary>
        private float TowPull(float distance) => Mathf.InverseLerp(_towSlackLength, _towFullPullLength, distance);

        // ── Own movement vs. partner: Tow pull and the leash (each player's own machine) ──

        /// <summary>
        /// Runs on this player's own machine, which simulates their movement. Every effect here only
        /// changes this player's own movement, so nothing is yanked across the network.
        ///
        /// Records the partner's replicated position as breadcrumbs, so any pull follows the path
        /// the partner ran instead of dragging straight at them. Then, in priority order:
        ///  1. Being towed by the partner: the Tow pull.
        ///  2. Leash (heavy drag): past _leashLength, moving away from the partner is slowed, and
        ///     when the partner moves away from us we're dragged along at their (slowed) speed.
        ///     Suspended during a Slingshot/Tow between the pair, while flying from a launch, and for
        ///     _leashRespawnGrace seconds after either player teleports (respawn).
        /// </summary>
        private void UpdatePartnerPull()
        {
            PlayerTether mate = RopesCut ? null : PartnerTether();
            if (mate == null)
            {
                ClearPartnerTracking();
                return;
            }

            float dt = Time.fixedDeltaTime;
            Vector3 matePos = mate.transform.position;
            Vector3 myPos = transform.position;
            bool teleported = _hasMateTracking && ((matePos - _lastMatePos).sqrMagnitude > TeleportSqr
                                                   || (myPos - _lastMyPos).sqrMagnitude > TeleportSqr);
            if (!_hasMateTracking || teleported)
            {
                _trail.Clear();
                _leaderRunDir = Vector3.zero;
                _mateVelocity = Vector3.zero;
                if (teleported) _leashGraceTimer = _leashRespawnGrace;
            }
            else
            {
                Vector3 step = Vector3.ProjectOnPlane(matePos - _lastMatePos, Vector3.up) / dt;
                _mateVelocity = Vector3.Lerp(_mateVelocity, step, 0.3f); // replicated position steps unevenly
            }
            _lastMatePos = matePos;
            _lastMyPos = myPos;
            _hasMateTracking = true;
            _leashGraceTimer -= dt;
            RecordTrail(matePos);

            _controller.LeashAwayDir = Vector3.zero;
            _controller.TowVelocity = Vector3.zero;

            // Either of the pair knocked down: no leash and no pull, so a flung ragdoll doesn't drag its
            // teammate along (user report 2026-12-04). Once both are up, the same grace as after a respawn,
            // so a pair thrown past the leash length isn't yanked at full strength the instant they stand.
            if (IsDown || mate.IsDown)
            {
                _pairWasDown = true;
                // Pull: our partner is reeling our ragdoll in. We move our own body (like Tow), on our own machine.
                if (_ragdoll != null && _ragdoll.IsRagdolled && mate.IsPulling(this))
                    _ragdoll.ApplyPull(mate.AttachPoint + Vector3.up * _pullAimHeight,
                                       _pullReelSpeed, _pullReelAccel, _pullArriveDistance);
                return;
            }
            if (_pairWasDown)
            {
                _pairWasDown = false;
                _leashGraceTimer = Mathf.Max(_leashGraceTimer, _leashRespawnGrace);
            }

            float distance = Vector3.Distance(AttachPoint, mate.AttachPoint);

            if (mate._state.Value == TetherState.Towing && mate._partnerId.Value == NetworkObjectId)
            {
                float towSpeed = mate._leaderSpeed.Value * _towSpeedFraction * TowPull(distance);
                _controller.TowVelocity = PullAlongTrail(matePos, towSpeed);
                return;
            }

            bool contract = (_state.Value != TetherState.Idle && _partnerId.Value == mate.NetworkObjectId)
                            || (mate._state.Value != TetherState.Idle && mate._partnerId.Value == NetworkObjectId);
            if (contract || _leashGraceTimer > 0f || _controller.IsLaunched || distance <= _leashLength)
                return;

            // Ramp in over a few metres so hitting the leash isn't a sudden wall.
            float over = Mathf.InverseLerp(_leashLength, _leashLength + _leashRampDistance, distance);
            Vector3 awayFromMate = Vector3.ProjectOnPlane(myPos - matePos, Vector3.up).normalized;
            _controller.LeashAwayDir = awayFromMate;
            _controller.LeashAwayFactor = Mathf.Lerp(1f, _leashAwaySpeedFactor, over);

            float mateLeaving = Vector3.Dot(_mateVelocity, -awayFromMate);
            if (mateLeaving > 0f)
                _controller.TowVelocity = PullAlongTrail(matePos, mateLeaving * _leashDragFactor * over);
        }

        private const float TeleportSqr = 8f * 8f;
        private bool _pairWasDown;

        private PlayerTether PartnerTether()
        {
            if (!InGame || _player == null || _player.Partner == null) return null;
            var mate = _player.Partner.GetComponent<PlayerTether>();
            return mate != null && mate.IsSpawned && mate.InGame ? mate : null;
        }

        private void ClearPartnerTracking()
        {
            _trail.Clear();
            _leaderRunDir = Vector3.zero;
            _hasMateTracking = false;
            _controller.TowVelocity = Vector3.zero;
            _controller.LeashAwayDir = Vector3.zero;
        }

        /// <summary>Adds the partner's position to the path every _trailSpacing metres and tracks their run direction.</summary>
        private void RecordTrail(Vector3 matePos)
        {
            if (_trail.Count > 0 && (matePos - _lastTrailPoint).sqrMagnitude < _trailSpacing * _trailSpacing) return;

            if (_trail.Count > 0)
                _leaderRunDir = Vector3.ProjectOnPlane(matePos - _lastTrailPoint, Vector3.up).normalized;
            if (_trail.Count >= MaxTrailPoints) _trail.Dequeue();
            _trail.Enqueue(matePos);
            _lastTrailPoint = matePos;
        }

        /// <summary>
        /// Horizontal pull of <paramref name="speed"/> toward the next point on the partner's path.
        /// Catch-up only: zero once we're level with or ahead of them along the way they're running,
        /// so a player who ran past isn't dragged back. Uses run direction, not facing, so the
        /// partner glancing back doesn't cut the pull.
        /// </summary>
        private Vector3 PullAlongTrail(Vector3 matePos, float speed)
        {
            if (speed <= 0f || Vector3.Dot(transform.position - matePos, _leaderRunDir) > 0f) return Vector3.zero;

            Vector3 dir = Vector3.ProjectOnPlane(NextTrailPoint(matePos) - transform.position, Vector3.up);
            return dir.sqrMagnitude < 0.0001f ? Vector3.zero : dir.normalized * speed;
        }

        /// <summary>
        /// Drops path points already reached, or already passed (further from the leader than we
        /// are, e.g. after running ahead under our own steam). Falls back to the leader if none remain.
        /// </summary>
        private Vector3 NextTrailPoint(Vector3 leaderPos)
        {
            Vector3 me = transform.position;
            float myDistToLeader = FlatDistance(me, leaderPos);
            while (_trail.Count > 0)
            {
                Vector3 point = _trail.Peek();
                if (FlatDistance(me, point) > _trailReachRadius && FlatDistance(point, leaderPos) < myDistToLeader)
                    return point;
                _trail.Dequeue();
            }
            return leaderPos;
        }

        private static float FlatDistance(Vector3 a, Vector3 b) => Vector2.Distance(new Vector2(a.x, a.z), new Vector2(b.x, b.z));

        /// <summary>
        /// The player closest to the centre of the camera view, within _aimAngle (GDD §5.4: rival
        /// by aim-target); otherwise your partner (partner by default); otherwise the nearest one,
        /// for players with no partner (solo team). Skips anyone beyond maxDistance, on cooldown,
        /// or already in a rope.
        /// </summary>
        private PlayerTether FindTarget(float maxDistance)
        {
            Camera cam = Camera.main;
            PlayerTether aimed = null;
            PlayerTether partner = null;
            PlayerTether nearest = null;
            float bestAngle = _aimAngle;
            float bestDist = maxDistance;

            foreach (var other in Spawned)
            {
                if (other == this || !other.IsFree) continue;
                if (_nextAllowedTime.TryGetValue(other.NetworkObjectId, out float t) && Time.time < t) continue;

                float dist = Vector3.Distance(AttachPoint, other.AttachPoint);
                if (dist > maxDistance) continue;
                if (IsPartner(other)) partner = other;
                if (dist <= bestDist)
                {
                    nearest = other;
                    bestDist = dist;
                }

                if (cam == null) continue;
                float angle = Vector3.Angle(cam.transform.forward, other.AttachPoint - cam.transform.position);
                if (angle < bestAngle)
                {
                    aimed = other;
                    bestAngle = angle;
                }
            }
            return aimed != null ? aimed : partner != null ? partner : nearest;
        }

        private bool IsPartner(PlayerTether other) =>
            other != null && _player != null && _player.IsTeammateOf(other._player);

        private float CooldownFor(PlayerTether other) => IsPartner(other) ? _cooldown : _rivalCooldown;

        /// <summary>
        /// Tow target: your partner, if they're free and within maxDistance, else null. Tow is a
        /// teammate catch-up move (user decision 2026-10-12, a deviation from GDD §5.4's "any
        /// player" rule), so solo players (duel, FFA) have no Tow. Ignores aim; no cooldown.
        /// </summary>
        private PlayerTether FindTowTarget(float maxDistance)
        {
            foreach (var other in Spawned)
            {
                if (other == this || !other.IsFree || !IsPartner(other)) continue;
                if (Vector3.Distance(AttachPoint, other.AttachPoint) <= maxDistance) return other;
            }
            return null;
        }

        /// <summary>
        /// Pull target: your partner, if they're a limp ragdoll, not in or on any rope, and within
        /// maxDistance, else null. Teammates only, like Tow.
        /// </summary>
        private PlayerTether FindPullTarget(float maxDistance)
        {
            foreach (var other in Spawned)
            {
                if (other == this || !IsPartner(other) || !RagdollController.IsPlayerRagdolled(other)) continue;
                if (other._state.Value != TetherState.Idle || other.FindHolder() != null) continue;
                if (Vector3.Distance(AttachPoint, other.AttachPoint) <= maxDistance) return other;
            }
            return null;
        }

        /// <summary>Not anchoring, towing, pulling, or on anyone else's rope.</summary>
        private bool IsFree => _state.Value == TetherState.Idle && FindHolder() == null && !IsDown;

        /// <summary>
        /// The player holding us on their rope (in <paramref name="state"/>, or any state if null),
        /// or null. While held, our own range preview is hidden, since it would just overlap their rope.
        /// </summary>
        private PlayerTether FindHolder(TetherState? state = null)
        {
            foreach (var other in Spawned)
            {
                if (other == this || other._state.Value == TetherState.Idle) continue;
                if (state.HasValue && other._state.Value != state.Value) continue;
                if (other._partnerId.Value == NetworkObjectId) return other;
            }
            return null;
        }

        private PlayerTether ResolvePartner()
        {
            return NetworkManager.SpawnManager.SpawnedObjects.TryGetValue(_partnerId.Value, out var obj)
                ? obj.GetComponent<PlayerTether>()
                : null;
        }

        // ── Partner: launch event ─────────────────────────────────────────────

        /// <summary>Sent by the anchor; runs on this player's owner, who simulates their own movement.</summary>
        [Rpc(SendTo.Owner)]
        private void SlingshotRpc(Vector3 velocity, ulong anchorObjectId)
        {
            // No stun, so the partner can still steer; the launch holds until they land.
            _controller.Knockback(velocity, 0f, this);

            if (NetworkManager.SpawnManager.SpawnedObjects.TryGetValue(anchorObjectId, out var anchor))
                StartCoroutine(PassThroughAnchor(anchor.GetComponentsInChildren<Collider>()));
        }

        private IEnumerator PassThroughAnchor(Collider[] anchorColliders)
        {
            SetIgnoreCollision(anchorColliders, true);
            yield return new WaitForSeconds(_passThroughTime);
            SetIgnoreCollision(anchorColliders, false);
        }

        private void SetIgnoreCollision(Collider[] others, bool ignore)
        {
            foreach (var other in others)
                if (other != null && other.enabled) // anchor may have left mid-flight; ragdoll bone colliders are off
                    Physics.IgnoreCollision(_cc, other, ignore);
        }

        // ── Rope visuals: partner rope + rival rope on every peer ──

        private void LateUpdate()
        {
            DrawPartnerRope();
            DrawRivalRope();
        }

        /// <summary>
        /// GDD §5.3 Idle state: teammates are roped together for the whole race, purely visually.
        /// Exactly one of the pair draws it (lower NetworkObjectId), on every peer. Slingshot or
        /// Tow between the two pulls this same rope taut, so releasing a slingshot lets the slack
        /// back out and the rope whips after the launched partner.
        /// </summary>
        private void DrawPartnerRope()
        {
            PlayerTether mate = IsSpawned && InGame && _player != null && _player.Partner != null
                ? _player.Partner.GetComponent<PlayerTether>()
                : null;
            if (mate == null || !mate.IsSpawned || !mate.InGame || mate.NetworkObjectId < NetworkObjectId)
            {
                _partnerRope.Hide();
                return;
            }

            float tension = Mathf.Max(ContractTensionWith(mate), mate.ContractTensionWith(this));
            if (!RopesCut && _partnerRope.Snapped)
                _partnerRope.Restore(); // a new race
            else if (RopesCut && !_partnerRope.Snapped)
                SnapRope(_partnerRope, mate, tension);
            bool pulling = IsPulling(mate) || mate.IsPulling(this);
            // Goes fully tense exactly where the leash starts dragging, so what you see matches what you feel.
            TickRope(_partnerRope, mate, tension, _leashLength, pulling ? PullColor : _tautColor);
        }

        /// <summary>A Slingshot on a rival: its own rope, shown only while anchored.</summary>
        private void DrawRivalRope()
        {
            if (!RopesCut && _rivalRope.Snapped)
                _rivalRope.Restore();
            else if (RopesCut && !_rivalRope.Snapped && _rivalRopeTarget != null)
                SnapRope(_rivalRope, _rivalRopeTarget, _rivalRopeTension);

            if (_rivalRope.Snapped)
            {
                if (_rivalRopeTarget != null && _rivalRopeTarget.IsSpawned)
                    _rivalRope.TickSnapped(AttachPoint, _rivalRopeTarget.AttachPoint);
                else
                    _rivalRope.Hide();
                return;
            }

            PlayerTether target = IsSpawned && _state.Value != TetherState.Idle ? ResolvePartner() : null;
            if (target == null || IsPartner(target))
            {
                _rivalRope.Hide();
                _rivalRopeTarget = null;
                return;
            }
            _rivalRopeTarget = target;
            _rivalRopeTension = _tension.Value;
            TickRope(_rivalRope, target, _tension.Value, _maxRopeLength);
        }

        /// <summary>Final-stretch SNAP: breaks the rope, with the sound at its middle if it was on screen.</summary>
        private void SnapRope(RopeVisual rope, PlayerTether other, float tension)
        {
            // Past max length the rope is drawn at full tension, so it snaps hardest.
            if (Vector3.Distance(AttachPoint, other.AttachPoint) > _leashLength) tension = 1f;
            if (rope.Visible && _snapSound != null)
                _snapAudio.PlayOneShot(_snapSound, _snapVolume);
            rope.Snap(tension);
        }

        /// <summary>Tension of this player's active move if it targets <paramref name="other"/>, else 0.</summary>
        private float ContractTensionWith(PlayerTether other) =>
            _state.Value != TetherState.Idle && _partnerId.Value == other.NetworkObjectId ? _tension.Value : 0f;

        private bool IsPulling(PlayerTether other) =>
            _state.Value == TetherState.Pulling && _partnerId.Value == other.NetworkObjectId;

        private bool InGame => gameObject.scene.name == LobbyManager.GameSceneName;

        /// <summary>
        /// Colour, width and strain for a rope from this player to <paramref name="other"/>. Black
        /// when slack (easy to see on the light floor), red as tension builds. Past
        /// <paramref name="maxLength"/> it's rigidly straight (full tension) and thins and darkens
        /// over the next (_towBreakLength - _maxRopeLength) metres, the distance at which a tow snaps.
        /// No wobble: the user wanted overstretched rope to read as extremely tense (2026-10-12).
        /// </summary>
        private void TickRope(RopeVisual rope, PlayerTether other, float tension, float maxLength, Color? tautColor = null)
        {
            Vector3 from = AttachPoint;
            Vector3 to = other.AttachPoint;
            float distance = Vector3.Distance(from, to);
            Color taut = tautColor ?? _tautColor;

            if (distance <= maxLength)
            {
                rope.Tick(from, to, tension, maxLength, Color.Lerp(_slackColor, taut, tension), _ropeWidth);
                return;
            }

            float strain = Mathf.InverseLerp(maxLength, maxLength + (_towBreakLength - _maxRopeLength), distance);
            rope.Tick(from, to, 1f, maxLength, Color.Lerp(taut, _snapColor, strain),
                      _ropeWidth * Mathf.Lerp(1f, _snapWidthFactor, strain));
        }

        // ── Owner: HUD (TEMP greybox OnGUI, replaced in the M4 presentation pass) ──

        private static readonly Color ReadyColor = new(0.2f, 0.75f, 0.35f);
        private static readonly Color CooldownColor = new(0.45f, 0.45f, 0.5f);
        private static readonly Color TowColor = new(0.25f, 0.55f, 0.95f);
        private static readonly Color PullColor = new(1f, 0.65f, 0.1f); // orange: rope and HUD while pulling
        private GUIStyle _hudLabel;
        private GUIStyle _markerLabel;

        /// <summary>
        /// Bottom-centre tether status for the local player: tension while anchored, otherwise
        /// one cooldown bar per partner still cooling down (cooldown is per partner), or READY.
        /// </summary>
        private void OnGUI()
        {
            if (!IsOwner || !IsSpawned || gameObject.scene.name != LobbyManager.GameSceneName) return;
            if (RopesCut) return; // PlayerShove owns the HUD from here
            _hudLabel ??= new GUIStyle(GUI.skin.label)
                { fontSize = 18, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };

            const float width = 280f;
            const float height = 30f;
            float x = (Screen.width - width) * 0.5f;
            float y = Screen.height - 80f;

            if (_state.Value == TetherState.Anchored)
            {
                DrawBar(new Rect(x, y, width, height), _tension.Value, _tautColor, $"TENSION {_tension.Value * 100f:0}%");
                return;
            }
            if (_state.Value == TetherState.Towing)
            {
                DrawBar(new Rect(x, y, width, height), _tension.Value, TowColor, $"TOWING {PlayerName(_partnerId.Value)}");
                return;
            }
            if (_state.Value == TetherState.Pulling)
            {
                DrawBar(new Rect(x, y, width, height), 1f, PullColor, $"PULLING {PlayerName(_partnerId.Value)}");
                return;
            }
            PlayerTether pulledBy = FindHolder(TetherState.Pulling);
            if (pulledBy != null)
            {
                DrawBar(new Rect(x, y, width, height), 1f, PullColor, $"BEING PULLED BY {PlayerName(pulledBy.NetworkObjectId)}");
                return;
            }
            PlayerTether towedBy = FindHolder(TetherState.Towing);
            if (towedBy != null)
            {
                DrawBar(new Rect(x, y, width, height), towedBy._tension.Value, TowColor,
                        $"TOWED BY {PlayerName(towedBy.NetworkObjectId)}");
                return;
            }

            if (_previewTarget != null)
                DrawTargetMarker(_previewTarget);

            int rows = 0;
            foreach (var pair in _nextAllowedTime)
            {
                float remaining = pair.Value - Time.time;
                if (remaining <= 0f) continue;

                string name = PlayerName(pair.Key);
                var rect = new Rect(x, y - rows * (height + 6f), width, height);
                float total = NetworkManager.SpawnManager.SpawnedObjects.TryGetValue(pair.Key, out var obj)
                    ? CooldownFor(obj.GetComponent<PlayerTether>())
                    : _cooldown;
                DrawBar(rect, 1f - remaining / total, CooldownColor, $"SLINGSHOT {name}  {remaining:0.0}s");
                rows++;
            }

            if (rows == 0)
                DrawBar(new Rect(x, y, width, height), 1f, ReadyColor, "SLINGSHOT READY");
        }

        /// <summary>
        /// Small green ▼ above the head of the player a Slingshot press would pick. Only shown in range,
        /// with no line or distance text (user, 2026-10-30: the always-on preview was too busy).
        /// </summary>
        private void DrawTargetMarker(PlayerTether target)
        {
            Camera cam = Camera.main;
            if (cam == null) return;

            Vector3 head = target.AttachPoint + Vector3.up * (target._cc.height * 0.5f + 1f);
            Vector3 screen = cam.WorldToScreenPoint(head);
            if (screen.z <= 0f) return; // behind the camera

            _markerLabel ??= new GUIStyle(_hudLabel) { fontSize = 30 };
            var rect = new Rect(screen.x - 20f, Screen.height - screen.y - 36f, 40f, 36f);
            Color previous = GUI.contentColor;
            GUI.contentColor = ReadyColor;
            GUI.Label(rect, "▼", _markerLabel);
            GUI.contentColor = previous;
        }

        private string PlayerName(ulong networkObjectId) =>
            NetworkManager.SpawnManager.SpawnedObjects.TryGetValue(networkObjectId, out var obj)
                ? $"Player {obj.OwnerClientId}"
                : "Player";

        private void DrawBar(Rect rect, float fill, Color color, string text)
        {
            GUI.Box(rect, GUIContent.none);
            Color previous = GUI.color;
            GUI.color = color;
            GUI.DrawTexture(new Rect(rect.x + 2f, rect.y + 2f, (rect.width - 4f) * Mathf.Clamp01(fill), rect.height - 4f),
                            Texture2D.whiteTexture);
            GUI.color = previous;
            GUI.Label(rect, text, _hudLabel);
        }
    }
}
