using UnityEngine;

namespace SyncRush
{
    /// <summary>Knocks back any player whose collider enters it — used by the pendulum's ball.</summary>
    [RequireComponent(typeof(Collider))]
    public class PendulumHazard : MonoBehaviour
    {
        [Tooltip("Knockback speed applied away from this hazard, in m/s.")]
        [SerializeField] private float _knockbackForce = 25f;

        [Tooltip("Extra upward speed added to the knockback so hits arc away instead of just sliding.")]
        [SerializeField] private float _upwardBoost = 7f;

        [Tooltip("A hit from this hazard knocks the player down into a ragdoll (if fast enough, see RagdollController).")]
        [SerializeField] private bool _ragdolls = true;

        [Tooltip("Seconds of hit-stun (no movement input, no airborne knockback decay) after a hit.")]
        [SerializeField] private float _stunTime = 0.6f;

        [Tooltip("The hit always throws the player at least this many times the ball's own speed along its swing, " +
                 "so the ball can't overtake them and pass through (it moves ~32 m/s at the bottom of the swing).")]
        [SerializeField] private float _outrunBallFactor = 1.2f;

        // The ball is a trigger with no solid collider, so only the knockback gets the player out of it.
        private Vector3 _lastPosition;
        private Vector3 _velocity;

        private void Reset()
        {
            GetComponent<Collider>().isTrigger = true;
        }

        private void OnEnable()
        {
            _lastPosition = transform.position;
            _velocity = Vector3.zero;
        }

        private void FixedUpdate()
        {
            _velocity = (transform.position - _lastPosition) / Time.fixedDeltaTime;
            _lastPosition = transform.position;
        }

        private void OnTriggerEnter(Collider other)
        {
            var player = other.GetComponentInParent<SyncRushPlayerController>();
            if (player == null)
                return;

            Vector3 away = player.transform.position - transform.position;
            away.y = 0f;
            if (away.sqrMagnitude < 0.0001f)
                away = -transform.forward;
            away.Normalize();

            Vector3 hit = away * _knockbackForce;

            // A 20 m/s push straight away from the ball is slower than the ball itself near the bottom
            // of the swing, so it caught up and the player ended up inside it. Top up the push along
            // the swing direction until the player outruns the ball.
            Vector3 ballVelocity = new Vector3(_velocity.x, 0f, _velocity.z);
            float ballSpeed = ballVelocity.magnitude;
            if (ballSpeed > 0.01f)
            {
                Vector3 swingDir = ballVelocity / ballSpeed;
                float shortfall = ballSpeed * _outrunBallFactor - Vector3.Dot(hit, swingDir);
                if (shortfall > 0f)
                    hit += swingDir * shortfall;
            }

            // Knockback overwrites rather than adds, so the player's two colliders both entering
            // the ball on the same tick no longer stack into a double-strength hit.
            player.Knockback(hit + Vector3.up * _upwardBoost, _stunTime, this, _ragdolls);
        }
    }
}
