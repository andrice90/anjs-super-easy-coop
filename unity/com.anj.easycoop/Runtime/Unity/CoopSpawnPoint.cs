using System.Collections.Generic;
using UnityEngine;

namespace EasyCoop
{
    /// <summary>Where players come in. Put one per player in the scene. With too few they share, side by side.</summary>
    public sealed class CoopSpawnPoint : MonoBehaviour
    {
        const float Apart = 1.5f;
        static readonly List<CoopSpawnPoint> points = new List<CoopSpawnPoint>();
        static int next;

        void OnEnable() => points.Add(this);
        void OnDisable() { points.Remove(this); if (points.Count == 0) next = 0; }

        internal static void Next(out Vector3 at, out Quaternion turned)
        {
            points.Sort((a, b) => string.CompareOrdinal(a.name, b.name));
            int n = next++;
            if (points.Count == 0) { at = Vector3.right * (n * Apart); turned = Quaternion.identity; return; }
            var p = points[n % points.Count].transform;
            at = p.position + p.right * (n / points.Count * Apart);
            turned = p.rotation;
        }

        void OnDrawGizmos()
        {
            Gizmos.color = Color.cyan;
            Gizmos.DrawWireSphere(transform.position, 0.4f);
            Gizmos.DrawRay(transform.position, transform.forward);
        }
    }
}
