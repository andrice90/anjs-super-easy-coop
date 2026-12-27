using System.Collections.Generic;
using UnityEngine;

namespace EasyCoop
{
    /// <summary>
    /// A view for each player at this PC. Put it on the game's camera: that one becomes the first player's, and it's copied for
    /// the rest. Each copy gets its player by CoopCamera.only, and by a SetCoopTarget(Transform) message for a camera script of your own.
    /// </summary>
    [RequireComponent(typeof(Camera))]
    public sealed class CoopSplitScreen : MonoBehaviour
    {
        readonly List<Camera> views = new List<Camera>();
        readonly List<Transform> targets = new List<Transform>();
        readonly List<Transform> shown = new List<Transform>();

        void Awake() => views.Add(GetComponent<Camera>());

        void LateUpdate()
        {
            CoopCamera.Targets(targets);
            if (targets.Count == 0 || Same()) return;
            shown.Clear();
            shown.AddRange(targets);
            while (views.Count > Mathf.Max(1, targets.Count)) { Destroy(views[views.Count - 1].gameObject); views.RemoveAt(views.Count - 1); }
            while (views.Count < targets.Count) views.Add(Copy());
            for (int i = 0; i < targets.Count; i++)
            {
                views[i].rect = RectFor(i, targets.Count);
                if (views[i].TryGetComponent<CoopCamera>(out var follow)) follow.only = targets[i];
                views[i].SendMessage("SetCoopTarget", targets[i], SendMessageOptions.DontRequireReceiver);
            }
        }

        bool Same()
        {
            if (shown.Count != targets.Count) return false;
            for (int i = 0; i < shown.Count; i++) if (shown[i] != targets[i]) return false;
            return true;
        }

        Camera Copy()
        {
            // Copied while switched off, so the copy loses this script and its ears (Unity allows one listener) before it wakes up.
            bool on = gameObject.activeSelf;
            gameObject.SetActive(false);
            var copy = Instantiate(gameObject, transform.parent);
            gameObject.SetActive(on);
            copy.name = name + " (player " + (views.Count + 1) + ")";
            copy.tag = "Untagged";
            DestroyImmediate(copy.GetComponent<CoopSplitScreen>());
            if (copy.TryGetComponent<AudioListener>(out var ears)) DestroyImmediate(ears);
            copy.SetActive(true);
            return copy.GetComponent<Camera>();
        }

        /// <summary>Two side by side (one above the other would be too flat), then a grid. A last row that isn't full is stretched.</summary>
        public static Rect RectFor(int i, int n)
        {
            int columns = Mathf.CeilToInt(Mathf.Sqrt(n)), rows = Mathf.CeilToInt(n / (float)columns);
            int row = i / columns, inRow = row == rows - 1 ? n - row * columns : columns;
            return new Rect(i % columns / (float)inRow, 1f - (row + 1f) / rows, 1f / inRow, 1f / rows);
        }
    }
}
