using UnityEngine;
using UnityEngine.InputSystem;

namespace EasyCoop
{
    /// <summary>
    /// A plain panel for turn-based games: the choices of whoever's turn it is at this PC, for mouse, keys 1 to 9 and pads.
    /// Phones show the same choices themselves. Add it to any object, or draw seat.View.Choices in the game's own UI.
    /// </summary>
    public sealed class CoopTurnPanel : MonoBehaviour
    {
        int focus;
        Seat last;
        GUIStyle label, button;

        /// <summary>The player at this PC who has something to press now. Phones have their own screens.</summary>
        public static Seat Current()
        {
            if (!Coop.Running) return null;
            foreach (var s in Coop.Players)
                if (Coop.Session.IsLocal(s) && (s.Source == SeatSource.Keyboard || s.Source == SeatSource.Pad) && !s.BotDriven && s.View.Choices.Count > 0) return s;
            return null;
        }

        void Update()
        {
            var s = Current();
            if (s != last) { last = s; focus = 0; }
            if (s == null) return;
            int n = s.View.Choices.Count;
            focus = Mathf.Clamp(focus, 0, n - 1);
            if (CoopMenu.Pointed(out var at, out bool pressed))
                for (int i = 0; i < n; i++)
                    if (Place(i, n).Contains(at)) { focus = i; if (pressed) { Press(s, i); return; } }
            var keys = Keyboard.current;
            if (keys != null && s.Source == SeatSource.Keyboard)
                for (int i = 0; i < Mathf.Min(n, 9); i++)
                    if (keys[Key.Digit1 + i].wasPressedThisFrame) { Press(s, i); return; }
            foreach (var p in Coop.Manager.Devices.Presses)
            {
                if (p.Device != s.DeviceKey) continue; // only the one whose turn it is
                if (p.X != 0 || p.Y != 0) focus = (focus + (p.X > 0 || p.Y < 0 ? 1 : -1) + n) % n;
                if (p.Confirm) { Press(s, focus); return; }
            }
        }

        /// <summary>In units of a screen 720 high.</summary>
        static Rect Place(int i, int n)
        {
            float width = Screen.width * 720f / Screen.height, each = Mathf.Min(170f, (width - 40f) / n);
            return new Rect(width / 2 - each * n / 2 + each * i + 4, 600, each - 8, 60);
        }

        static void Press(Seat s, int i)
        {
            if (i >= s.View.Choices.Count) return;
            var c = s.View.Choices[i];
            if (!c.Disabled) Coop.Session.Submit(s, c.Kind, c.A, c.B);
        }

        void OnGUI()
        {
            var s = Current();
            if (s == null) return;
            if (label == null)
            {
                label = new GUIStyle(GUI.skin.label) { fontSize = 22, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
                button = new GUIStyle(GUI.skin.button) { fontSize = 20, fontStyle = FontStyle.Bold };
            }
            float scale = Screen.height / 720f, width = Screen.width / scale;
            GUI.matrix = Matrix4x4.Scale(new Vector3(scale, scale, 1f));
            int n = s.View.Choices.Count;
            GUI.Label(new Rect(width / 2 - 400, 560, 800, 34), s.Name + ": " + s.View.Title, label);
            for (int i = 0; i < n; i++)
            {
                var c = s.View.Choices[i];
                GUI.enabled = !c.Disabled;
                GUI.backgroundColor = i == focus ? Color.yellow : c.Selected ? Color.green : Color.white;
                GUI.Label(Place(i, n), c.Label, button);
                GUI.enabled = true;
                GUI.backgroundColor = Color.white;
            }
        }
    }
}
