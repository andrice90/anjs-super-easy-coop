using System;

namespace EasyCoop
{
    /// <summary>Button numbers, the same on every device. A pad maps by position; a phone's buttons name one of these in the config.</summary>
    public enum CoopButton
    {
        A = 0, B = 1, X = 2, Y = 3, L = 4, R = 5, L2 = 6, R2 = 7,
        Start = 8, Select = 9, Up = 10, Down = 11, Left = 12, Right = 13,
    }

    /// <summary>
    /// One player's controls. Gameplay reads this and never a device, so a keyboard, a pad, a phone, a bot and a player on
    /// another PC all look the same to it.
    /// </summary>
    public struct CoopInput
    {
        /// <summary>Movement, -1 to 1. Y is up (forward).</summary>
        public float MoveX, MoveY;
        /// <summary>Aim direction, -1 to 1: the right stick, or the direction from the player to the mouse.</summary>
        public float AimX, AimY;
        /// <summary>Relative movement since the last tick: mouse look, or a phone's touchpad (in CSS pixels).</summary>
        public float LookX, LookY;
        /// <summary>Buttons held now, one bit per CoopButton.</summary>
        public ushort Held;
        /// <summary>Buttons pressed since the last tick, even if already let go.</summary>
        public ushort Pressed;

        public bool IsHeld(CoopButton b) => (Held & (1 << (int)b)) != 0;
        public bool WasPressed(CoopButton b) => (Pressed & (1 << (int)b)) != 0;

        public void Set(CoopButton b, bool held, bool pressed = false)
        {
            if (held) Held |= (ushort)(1 << (int)b);
            if (pressed) Pressed |= (ushort)(1 << (int)b);
        }

        /// <summary>Movement no longer than 1, so a diagonal on a keyboard isn't faster.</summary>
        public void ClampSticks()
        {
            Clamp(ref MoveX, ref MoveY);
            Clamp(ref AimX, ref AimY);
        }

        static void Clamp(ref float x, ref float y)
        {
            if (float.IsNaN(x) || float.IsInfinity(x)) x = 0f;
            if (float.IsNaN(y) || float.IsInfinity(y)) y = 0f;
            float length = (float)Math.Sqrt(x * x + y * y);
            if (length <= 1f) return;
            x /= length;
            y /= length;
        }
    }

    /// <summary>
    /// The latest controls from one seat's device. Devices feed it whenever they like, from any thread (a phone's socket
    /// thread does); Sample turns that into one steady CoopInput per tick, and never loses a quick tap in between.
    /// </summary>
    public sealed class SeatInput
    {
        /// <summary>A device not heard from for this long lets go of everything.</summary>
        public const double StaleSeconds = 1.0;
        /// <summary>How long TakePress remembers a press for a physics step that comes later.</summary>
        public const double BufferSeconds = 0.15;

        readonly object gate = new object();
        CoopInput latest;
        double fedAt = double.NegativeInfinity;
        bool fedSinceSample;
        readonly double[] pressedAt = new double[16];

        /// <summary>This tick's controls.</summary>
        public CoopInput Now { get; private set; }

        public SeatInput()
        {
            for (int i = 0; i < pressedAt.Length; i++) pressedAt[i] = double.NegativeInfinity;
        }

        public void Feed(in CoopInput input)
        {
            lock (gate)
            {
                float lookX = latest.LookX + input.LookX, lookY = latest.LookY + input.LookY;
                ushort pressed = (ushort)(latest.Pressed | input.Pressed | (input.Held & ~latest.Held));
                latest = input;
                latest.LookX = lookX;
                latest.LookY = lookY;
                latest.Pressed = pressed;
                latest.ClampSticks();
                fedSinceSample = true;
            }
        }

        /// <summary>Called once per tick by the session.</summary>
        internal void Sample(double now)
        {
            lock (gate)
            {
                if (fedSinceSample) fedAt = now;
                fedSinceSample = false;
                if (now - fedAt > StaleSeconds) latest = default;
                Now = latest;
                latest.LookX = latest.LookY = 0f;
                latest.Pressed = 0;
            }
            for (int i = 0; i < pressedAt.Length; i++)
                if ((Now.Pressed & (1 << i)) != 0) pressedAt[i] = now;
            clock = now;
        }

        double clock;

        /// <summary>
        /// True once per press, for code that runs in a physics step: a press isn't missed when no step falls in its frame,
        /// and isn't seen twice when two do.
        /// </summary>
        public bool TakePress(CoopButton b)
        {
            int i = (int)b;
            if (clock - pressedAt[i] > BufferSeconds) return false;
            pressedAt[i] = double.NegativeInfinity;
            return true;
        }

        public void Clear()
        {
            lock (gate) { latest = default; fedSinceSample = false; }
            Now = default;
            for (int i = 0; i < pressedAt.Length; i++) pressedAt[i] = double.NegativeInfinity;
        }
    }
}
