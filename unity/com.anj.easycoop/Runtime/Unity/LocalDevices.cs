using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;

namespace EasyCoop
{
    /// <summary>
    /// The keyboards and pads plugged into this PC. Each one that has a seat feeds it. Everything else about a device ends here:
    /// gameplay reads seat.Input.
    /// </summary>
    public sealed class LocalDevices : IDisposable
    {
        public const string KeyboardKey = "keyboard", SecondKeyboardKey = "keyboard2";
        const float DeadZone = 0.18f;

        /// <summary>What a device without a seat, or one in a menu, did this frame.</summary>
        public struct MenuPress
        {
            public string Device;
            public bool Confirm, Back, Start;
            public int X, Y;
        }

        /// <summary>This frame's presses for menus, one entry per device that pressed something.</summary>
        public readonly List<MenuPress> Presses = new List<MenuPress>();

        /// <summary>A solo game: whatever's picked up is the one player's, as in any single-player game.</summary>
        public bool OnePlayer { get; internal set; }
        CoopInput together;

        readonly CoopManager manager;
        readonly Dictionary<string, Vector2Int> leaning = new Dictionary<string, Vector2Int>();

        internal LocalDevices(CoopManager manager)
        {
            this.manager = manager;
            InputSystem.onDeviceChange += OnDeviceChange;
        }

        public void Dispose() => InputSystem.onDeviceChange -= OnDeviceChange;

        public static string KeyOf(Gamepad pad) => "pad:" + pad.deviceId;
        /// <summary>Two people on one keyboard: only where controllers are too, since that's a sofa.</summary>
        bool TwoKeyboards => manager.Session.Config.Controllers;

        void OnDeviceChange(InputDevice device, InputDeviceChange change)
        {
            if (!(device is Gamepad pad)) return;
            var seat = manager.Session.LocalSeat(KeyOf(pad));
            if (seat == null) return;
            if (change == InputDeviceChange.Disconnected || change == InputDeviceChange.Removed) manager.Session.Away(seat);
            else if (change == InputDeviceChange.Reconnected || change == InputDeviceChange.Added) manager.Session.Back(seat);
        }

        internal void Read()
        {
            Presses.Clear();
            together = default;
            var k = Keyboard.current;
            if (k != null)
            {
                Take(KeyboardKey, First(k, Mouse.current), k.spaceKey.wasPressedThisFrame, k.backspaceKey.wasPressedThisFrame, k.enterKey.wasPressedThisFrame);
                if (TwoKeyboards || OnePlayer) Take(SecondKeyboardKey, Second(k), k.rightCtrlKey.wasPressedThisFrame, false, k.numpadEnterKey.wasPressedThisFrame);
            }
            foreach (var pad in Gamepad.all)
                Take(KeyOf(pad), Pad(pad), pad.buttonSouth.wasPressedThisFrame, pad.buttonEast.wasPressedThisFrame, pad.startButton.wasPressedThisFrame);
            var one = OnePlayer ? manager.Session.LocalSeat(KeyboardKey) : null;
            if (one == null) return;
            if (together.AimX == 0f && together.AimY == 0f) AimByMouse(one, ref together);
            one.Controls.Feed(together);
        }

        static void Add(ref CoopInput to, in CoopInput i)
        {
            if (i.MoveX != 0f || i.MoveY != 0f) { to.MoveX = i.MoveX; to.MoveY = i.MoveY; }
            if (i.AimX != 0f || i.AimY != 0f) { to.AimX = i.AimX; to.AimY = i.AimY; }
            to.LookX += i.LookX;
            to.LookY += i.LookY;
            to.Held |= i.Held;
            to.Pressed |= i.Pressed;
        }

        void Take(string key, CoopInput input, bool confirm, bool back, bool start)
        {
            var seat = OnePlayer ? null : manager.Session.LocalSeat(key);
            if (OnePlayer) Add(ref together, input);
            if (seat != null)
            {
                if (key == KeyboardKey) AimByMouse(seat, ref input);
                seat.Controls.Feed(input);
            }
            var lean = new Vector2Int(Lean(input.MoveX), Lean(input.MoveY));
            leaning.TryGetValue(key, out var was);
            leaning[key] = lean;
            var p = new MenuPress { Device = key, Confirm = confirm, Back = back, Start = start, X = lean.x != was.x ? lean.x : 0, Y = lean.y != was.y ? lean.y : 0 };
            if (p.Confirm || p.Back || p.Start || p.X != 0 || p.Y != 0) Presses.Add(p);
        }

        static int Lean(float v) => v > 0.6f ? 1 : v < -0.6f ? -1 : 0;

        static CoopInput First(Keyboard k, Mouse m)
        {
            var i = new CoopInput
            {
                MoveX = (k.dKey.isPressed ? 1 : 0) - (k.aKey.isPressed ? 1 : 0),
                MoveY = (k.wKey.isPressed ? 1 : 0) - (k.sKey.isPressed ? 1 : 0),
            };
            Put(ref i, CoopButton.A, k.spaceKey);
            Put(ref i, CoopButton.B, k.eKey);
            Put(ref i, CoopButton.Y, k.fKey);
            Put(ref i, CoopButton.L, k.qKey);
            Put(ref i, CoopButton.X, k.leftCtrlKey);
            Put(ref i, CoopButton.L2, k.leftShiftKey);
            Put(ref i, CoopButton.Start, k.enterKey);
            Put(ref i, CoopButton.Select, k.tabKey);
            if (m == null) return i;
            var delta = m.delta.ReadValue();
            i.LookX = delta.x;
            i.LookY = delta.y;
            if (m.leftButton.isPressed || m.leftButton.wasPressedThisFrame)
            {
                Put(ref i, CoopButton.X, m.leftButton);
                Put(ref i, CoopButton.R2, m.leftButton);
            }
            Put(ref i, CoopButton.R, m.rightButton);
            return i;
        }

        static CoopInput Second(Keyboard k)
        {
            var i = new CoopInput
            {
                MoveX = (k.rightArrowKey.isPressed ? 1 : 0) - (k.leftArrowKey.isPressed ? 1 : 0),
                MoveY = (k.upArrowKey.isPressed ? 1 : 0) - (k.downArrowKey.isPressed ? 1 : 0),
            };
            Put(ref i, CoopButton.A, k.rightCtrlKey);
            Put(ref i, CoopButton.B, k.rightShiftKey);
            Put(ref i, CoopButton.X, k.slashKey);
            Put(ref i, CoopButton.R2, k.slashKey);
            Put(ref i, CoopButton.Y, k.periodKey);
            Put(ref i, CoopButton.Start, k.numpadEnterKey);
            return i;
        }

        static CoopInput Pad(Gamepad p)
        {
            var move = p.leftStick.ReadValue();
            var aim = p.rightStick.ReadValue();
            if (move.magnitude < DeadZone) move = p.dpad.ReadValue(); // both ways of walking, whichever the player reaches for
            if (aim.magnitude < DeadZone) aim = Vector2.zero;
            var i = new CoopInput { MoveX = move.x, MoveY = move.y, AimX = aim.x, AimY = aim.y };
            Put(ref i, CoopButton.A, p.buttonSouth);
            Put(ref i, CoopButton.B, p.buttonEast);
            Put(ref i, CoopButton.X, p.buttonWest);
            Put(ref i, CoopButton.Y, p.buttonNorth);
            Put(ref i, CoopButton.L, p.leftShoulder);
            Put(ref i, CoopButton.R, p.rightShoulder);
            Put(ref i, CoopButton.L2, p.leftTrigger);
            Put(ref i, CoopButton.R2, p.rightTrigger);
            Put(ref i, CoopButton.Start, p.startButton);
            Put(ref i, CoopButton.Select, p.selectButton);
            Put(ref i, CoopButton.Up, p.dpad.up);
            Put(ref i, CoopButton.Down, p.dpad.down);
            Put(ref i, CoopButton.Left, p.dpad.left);
            Put(ref i, CoopButton.Right, p.dpad.right);
            return i;
        }

        static void Put(ref CoopInput i, CoopButton b, ButtonControl control)
        {
            if (control.isPressed) i.Set(b, true);
            if (control.wasPressedThisFrame) i.Pressed |= (ushort)(1 << (int)b); // a tap that began and ended inside one frame
        }

        /// <summary>The way from the player's character to the pointer, on the screen: a mouse aims like a right stick.</summary>
        void AimByMouse(Seat seat, ref CoopInput i)
        {
            var mouse = Mouse.current;
            var body = manager.View.PlayerOf(seat);
            var camera = Camera.main;
            if (mouse == null || body == null || camera == null) return;
            var from = camera.WorldToScreenPoint(body.transform.position);
            var way = mouse.position.ReadValue() - new Vector2(from.x, from.y);
            if (from.z <= 0 || way.sqrMagnitude < 16f) return;
            way.Normalize();
            i.AimX = way.x;
            i.AimY = way.y;
        }

        /// <summary>Shake the pad or the phone of a player at this PC.</summary>
        public void Rumble(Seat seat, float strength, float seconds)
        {
            if (seat.Source == SeatSource.Phone) { manager.Session.Couch?.Buzz(seat, Mathf.RoundToInt(seconds * 1000f)); return; }
            foreach (var pad in Gamepad.all)
                if (OnePlayer ? pad == Gamepad.current : manager.Session.LocalSeat(KeyOf(pad)) == seat) manager.StartCoroutine(RumblePad(pad, strength, seconds));
        }

        static System.Collections.IEnumerator RumblePad(Gamepad pad, float strength, float seconds)
        {
            pad.SetMotorSpeeds(strength, strength);
            yield return new WaitForSecondsRealtime(seconds);
            pad.SetMotorSpeeds(0f, 0f);
        }
    }
}
