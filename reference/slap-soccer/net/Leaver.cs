using System.Collections;
using Unity.Netcode;
using UnityEngine;

namespace SlapSoccer.Net
{
    /// <summary>
    /// Exit animation for things events spawn (bonus balls, the red card, clones): every peer plays a quick
    /// pop-and-shrink (optionally rising and spinning) before the authority despawns it, instead of a hard vanish.
    /// Scale isn't network-synced, so each peer animates it locally; rise/spin move the transform on the authority
    /// (its NetworkTransform replicates that).
    /// </summary>
    public class Leaver : NetworkBehaviour
    {
        /// <summary>x = duration (> 0 means leaving), y = rise speed, z = spin speed (deg/s).</summary>
        readonly NetworkVariable<Vector3> leave = new NetworkVariable<Vector3>();

        bool leaving;
        float started, duration, rise, spin;
        Vector3 baseScale;

        public bool Leaving => leaving;

        /// <summary>Authority: animate `go` out over `seconds`, then despawn / destroy it. Works offline and for plain objects.</summary>
        public static void Remove(GameObject go, float seconds, float riseSpeed = 0f, float spinSpeed = 0f)
        {
            if (go == null) return;
            if (go.TryGetComponent(out Leaver l)) { l.Begin(seconds, riseSpeed, spinSpeed); return; }
            if (!NetAuthority.IsAuthority) return;
            // No Leaver (offline prefab): same animation, local only.
            var local = go.AddComponent<Leaver>();
            local.Begin(seconds, riseSpeed, spinSpeed);
        }

        void Begin(float seconds, float riseSpeed, float spinSpeed)
        {
            if (leaving || !NetAuthority.IsAuthority) return;
            if (IsSpawned) leave.Value = new Vector3(Mathf.Max(0.05f, seconds), riseSpeed, spinSpeed);
            StartLocal(seconds, riseSpeed, spinSpeed);
            StartCoroutine(RemoveAfter(seconds));
        }

        public override void OnNetworkSpawn()
        {
            leave.OnValueChanged += OnLeaveChanged;
            if (leave.Value.x > 0f) StartLocal(leave.Value.x, leave.Value.y, leave.Value.z);
        }

        public override void OnNetworkDespawn() => leave.OnValueChanged -= OnLeaveChanged;

        void OnLeaveChanged(Vector3 _, Vector3 v)
        {
            if (v.x > 0f) StartLocal(v.x, v.y, v.z);
        }

        void StartLocal(float seconds, float riseSpeed, float spinSpeed)
        {
            if (leaving) return;
            leaving = true;
            started = Time.time;
            duration = Mathf.Max(0.05f, seconds);
            rise = riseSpeed;
            spin = spinSpeed;
            baseScale = transform.localScale;
            // Out of play right away: no more goals, hits or bumps from something that's going.
            foreach (var c in GetComponentsInChildren<Collider>()) c.enabled = false;
            if (TryGetComponent(out Rigidbody rb) && NetAuthority.IsAuthority) rb.isKinematic = true;
            if (TryGetComponent(out SlapCharacter ch)) ch.enabled = false;
        }

        void Update()
        {
            if (!leaving) return;
            float k = Mathf.Clamp01((Time.time - started) / duration);
            float s = k < 0.2f ? Mathf.Lerp(1f, 1.15f, k / 0.2f) : Mathf.Lerp(1.15f, 0f, Mathf.SmoothStep(0f, 1f, (k - 0.2f) / 0.8f));
            transform.localScale = baseScale * Mathf.Max(s, 0.001f);
            if (NetAuthority.IsAuthority)
            {
                if (rise != 0f) transform.position += Vector3.up * (rise * Time.deltaTime);
                if (spin != 0f) transform.Rotate(Vector3.up, spin * Time.deltaTime, Space.World);
            }
        }

        IEnumerator RemoveAfter(float seconds)
        {
            yield return new WaitForSeconds(seconds);
            if (IsSpawned && NetworkObject != null) { if (IsServer) NetworkObject.Despawn(true); }
            else Destroy(gameObject);
        }
    }
}
