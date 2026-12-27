using System.Collections.Generic;
using UnityEngine;

namespace EasyCoop
{
    /// <summary>
    /// One camera that keeps every player at this PC in frame: it follows their middle and backs off as they spread. Put it on the
    /// game's camera in place of its follow script. It keeps the camera's own angle. For a split screen add CoopSplitScreen as well.
    /// </summary>
    [RequireComponent(typeof(Camera))]
    [DefaultExecutionOrder(9000)]
    public sealed class CoopCamera : MonoBehaviour
    {
        [Tooltip("How far back it stays from one player: world units, or the size of an orthographic view.")]
        public float nearest = 10f;
        public float furthest = 40f;
        [Tooltip("Room around the players, in world units.")]
        public float margin = 3f;
        public float smoothTime = 0.25f;
        [Tooltip("Follow only this one (a split screen sets it).")]
        public Transform only;

        Camera view;
        Vector3 middle, speed;
        float distance, distanceSpeed;
        bool started;

        void Awake()
        {
            view = GetComponent<Camera>();
            distance = nearest;
        }

        /// <summary>The players to look at: the ones at this PC, or everyone when nobody here is playing.</summary>
        public static void Targets(List<Transform> into)
        {
            into.Clear();
            if (!Coop.Available) return;
            bool anyHere = false;
            foreach (var s in Coop.Players) anyHere |= Coop.Session.IsLocal(s) && s.IsHuman && s.Here;
            foreach (var s in Coop.Players)
            {
                var e = Coop.PlayerOf(s);
                if (e != null && e.isActiveAndEnabled && (!anyHere || (Coop.Session.IsLocal(s) && s.IsHuman && s.Here))) into.Add(e.transform);
            }
        }

        static readonly List<Transform> targets = new List<Transform>();

        void LateUpdate()
        {
            targets.Clear();
            if (only != null) targets.Add(only); else Targets(targets);
            if (targets.Count == 0) return;
            // Measured across the view, so it works for a side view, from above, or at an angle.
            var turned = transform.rotation;
            var inverse = Quaternion.Inverse(turned);
            var low = Vector3.positiveInfinity;
            var high = Vector3.negativeInfinity;
            foreach (var t in targets)
            {
                var p = inverse * t.position;
                low = Vector3.Min(low, p);
                high = Vector3.Max(high, p);
            }
            float half = Mathf.Max((high.y - low.y) / 2f, (high.x - low.x) / 2f / Mathf.Max(0.1f, view.aspect)) + margin;
            float want = view.orthographic ? half : half / Mathf.Tan(view.fieldOfView * 0.5f * Mathf.Deg2Rad);
            want = Mathf.Clamp(want, nearest, furthest);
            var center = turned * ((low + high) / 2f);
            if (!started) { started = true; middle = center; distance = want; }
            middle = Vector3.SmoothDamp(middle, center, ref speed, smoothTime);
            distance = Mathf.SmoothDamp(distance, want, ref distanceSpeed, smoothTime);
            if (view.orthographic)
            {
                view.orthographicSize = distance;
                transform.position = middle - turned * Vector3.forward * furthest;
            }
            else transform.position = middle - turned * Vector3.forward * distance;
        }
    }
}
