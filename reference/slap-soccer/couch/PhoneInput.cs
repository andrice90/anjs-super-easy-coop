using SlapSoccer.Net;
using UnityEngine;

namespace SlapSoccer
{
    /// <summary>
    /// A phone's touchpad as a character's input (NetworkSlapCharacter.ServerInput; the character is server-owned, like a bot).
    /// There's no cursor to look at, so the pad is relative: finger movement pushes a hand offset around the shoulder, clamped
    /// to reach so going back responds at once. Offset length is walking speed and how fast it changes is swing speed, the same
    /// meanings the mouse has. Holding still keeps walking. Lifting draws the hand in just inside the dead zone: the body stops
    /// with the hand still pointing where you aimed, and a tap kicks that way.
    /// A fast swipe keeps its reach (SWIPE KEEPS REACH): a thumb flicked from the top of the pad to the bottom goes nearly
    /// straight, which on a relative pad drags the hand in through the shoulder and back out. While the finger's moving that
    /// fast the hand's held out at the reach the stroke started with and swings round the side instead; a slow, deliberate
    /// drag inward still draws it in, and so does stopping in the middle (after SWIPE HOLD).
    /// </summary>
    public class PhoneInput : CharacterInputSource
    {
        /// <summary>A phone not heard for this long lets go: hand at rest, standing still.</summary>
        const float StaleSeconds = 1f;
        /// <summary>A gap this long between reads (input frozen for an intro) means what piled up meanwhile is out of date.</summary>
        const float ResumeGapSeconds = 0.1f;
        /// <summary>A tap is over in an instant; hold the kick long enough for a physics step to see it.</summary>
        const float TapKickSeconds = 0.12f;

        public PhoneControl Control;
        public ulong PlayerId;

        /// <summary>Hardest swing since the last call (m/s), for the phone's debug readout.</summary>
        public float TakePeakSwing()
        {
            float peak = peakSwing;
            peakSwing = 0f;
            return peak;
        }

        public float SwingNow { get; private set; }

        /// <summary>The finger's movement as hand-target speed (m/s, flat world x and z), smoothed over a couple of steps. FLICK TO SHOOT reads it.</summary>
        public Vector2 PadVelocity => padVelocity;

        Vector2 offset, playout;
        // The swipe: how fast the hand target's moving (m/s), how much it counts as one (0..1), the reach it started from, and
        // which way round the shoulder it's going.
        Vector2 padVelocity, side;
        float swipe, swipeReach;
        bool live;
        float tapKickUntil, lastStep = -1f, peakSwing;
        SlapInput result;

        public override SlapInput ReadInput(SlapCharacter character)
        {
            // Other readers in the same step get the same answer.
            if (Mathf.Approximately(lastStep, Time.fixedTime)) return result;
            bool resumed = Time.fixedTime - lastStep > ResumeGapSeconds;
            lastStep = Time.fixedTime;
            result = Step(character, resumed);
            return result;
        }

        SlapInput Step(SlapCharacter character, bool resumed)
        {
            if (Control == null) return default;
            var arm = character.Arm;
            var t = SlapTuning.V;
            Control.Take(out float dx, out float dy, out bool finger, out bool kick, out bool tap, out float silent);

            if (arm != null)
            {
                SwingNow = arm.SwingPower;
                if (SwingNow > peakSwing) peakSwing = SwingNow;
            }
            if (silent > StaleSeconds || arm == null)
            {
                live = false;
                playout = Vector2.zero;
                swipe = 0f;
                return default;
            }

            Vector3 shoulder = arm.Shoulder.position;
            if (!live && finger)
            {
                // Pick up from wherever the hand is resting, so the first touch doesn't snap it.
                Vector3 hand = arm.PhysicsHandPosition - shoulder;
                offset = new Vector2(hand.x, hand.z);
                live = true;
            }

            // Screen up is away from the camera (+Z), and the camera never turns. Page y grows downward.
            // A giant's (BIG BOI, YUGE) reach is SizeScale times longer, and so is the hand's travel per pixel: the same thumb covers
            // the same share of the arm, walks as fast and swings as far round. SlapArm reads the hand's speeds back at normal size.
            float size = Mathf.Max(0.1f, character.SizeScale);
            float reach = SlapArm.UnlimitedReach ? 40f : arm.MaxReach * size;
            playout = resumed ? Vector2.zero : playout + new Vector2(dx, -dy) * (t.PadGain * size);
            playout = Vector2.ClampMagnitude(playout, reach * 2f);
            // Packets don't arrive in step with physics, and hand speed is measured per step: two in one step would read as
            // double the swing. Spread them out, and cap what a burst after a stall can do.
            Vector2 move = Vector2.ClampMagnitude(playout * t.PadPlayout, t.PadMaxHandSpeed * size * Time.fixedDeltaTime);
            playout -= move;
            offset = Vector2.ClampMagnitude(offset + move, reach);

            if (!finger && live)
            {
                float rest = RestRadius(character, t);
                float length = offset.magnitude;
                if (length > rest)
                {
                    float rate = t.PadReleaseSeconds > 0.001f ? reach / t.PadReleaseSeconds : float.MaxValue;
                    offset = offset / length * Mathf.MoveTowards(length, rest, rate * Time.fixedDeltaTime);
                }
            }

            Vector2 aim = KeepReach(character, move, finger, t);
            if (t.PhoneSlapLock > 0f && swipe > 0f) aim = SlapLock(character, aim, reach, t);

            if (tap) tapKickUntil = Time.fixedTime + TapKickSeconds;
            bool press = kick || Time.fixedTime < tapKickUntil;
            return new SlapInput
            {
                HandTarget = shoulder + new Vector3(aim.x, 0f, aim.y),
                HasHandTarget = live,
                Fire = press,
                Kick = press && !character.HoldingWeapon,
            };
        }

        /// <summary>
        /// Where the hand goes: the pad's straight-line offset, except during a fast swipe, when it's held out at no less than
        /// SWIPE KEEPS REACH of the reach the swipe started from. Below that it's bent round the side the stroke passes the
        /// shoulder on (the arm's own side for one dead through the middle), so the line becomes an arc.
        /// </summary>
        Vector2 KeepReach(SlapCharacter character, Vector2 move, bool finger, TuningValues t)
        {
            float dt = Time.fixedDeltaTime;
            padVelocity = Vector2.Lerp(padVelocity, move / dt, 1f - Mathf.Exp(-dt * 25f));
            float speed = padVelocity.magnitude;
            // Measured even with the arc off: SLAP LOCK uses it too.
            float size = Mathf.Max(0.1f, character.SizeScale);
            float fast = finger ? Mathf.InverseLerp(t.PadArcSpeed * 0.5f * size, t.PadArcSpeed * size, speed) : 0f;
            bool between = swipe < 0.05f;
            swipe = fast >= swipe ? fast : Mathf.MoveTowards(swipe, fast, dt / Mathf.Max(0.01f, t.PadArcHold));
            // Between swipes: the next one starts from where the hand was before this step's move (measured after it, a flick that
            // covers half a metre in its first step would already have lost that much), and forgets which way round the last one went.
            if (between)
            {
                swipeReach = (offset - move).magnitude;
                side = Vector2.zero;
            }

            float floor = swipeReach * t.PadArcKeep * swipe;
            float length = offset.magnitude;
            if (floor <= length + 1e-4f) return offset;

            Vector2 along = speed > 0.01f ? padVelocity / speed : Vector2.zero;
            Vector2 across = offset - along * Vector2.Dot(offset, along);
            if (across.magnitude > 0.15f * floor) side = across.normalized;
            else if (side == Vector2.zero)
            {
                // Dead through the middle: round the arm's side of the body, which is where a slap swings anyway.
                Vector3 out3 = character.Arm.Shoulder.position - character.transform.position;
                Vector2 armSide = new Vector2(out3.x, out3.z);
                armSide -= along * Vector2.Dot(armSide, along);
                side = armSide.sqrMagnitude > 1e-4f ? armSide.normalized : new Vector2(-along.y, along.x);
                if (side == Vector2.zero) side = Vector2.right;
            }
            Vector2 bent = offset + side * (floor * (1f - length / floor));
            return bent.sqrMagnitude > 1e-6f ? bent.normalized * floor : side * floor;
        }

        /// <summary>
        /// SLAP LOCK: the nearest opponent the swipe's about to pass (within LOCK ANGLE ahead, round the shoulder, and in reach) has
        /// the hand's distance from the shoulder pulled to theirs, so the arc goes through their head. Only the distance moves,
        /// never the angle: bending the angle toward them would slow the hand as it got there, and a slap needs speed.
        /// </summary>
        /// <summary>Degrees past an opponent the lock still holds.</summary>
        const float LockPast = 30f;

        Vector2 SlapLock(SlapCharacter character, Vector2 aim, float reach, TuningValues t)
        {
            float length = aim.magnitude;
            if (length < 1e-3f || padVelocity.sqrMagnitude < 1e-4f) return aim;
            // Which way the hand's going round the shoulder: +1 anticlockwise seen from above (x, z), -1 clockwise.
            float turn = Mathf.Sign(aim.x * padVelocity.y - aim.y * padVelocity.x);
            if (turn == 0f) return aim;
            Vector3 shoulder = character.Arm.Shoulder.position;
            float min = character.Arm.MinReach * character.SizeScale;
            float best = float.MaxValue, bestDistance = 0f, bestAhead = 0f;
            foreach (var c in SlapCharacter.All)
            {
                if (c == null || c == character || c.Team == character.Team || c.Squad == character.Squad || !c.Slappable) continue;
                Vector3 to3 = c.transform.position - shoulder;
                Vector2 to = new Vector2(to3.x, to3.z);
                float distance = to.magnitude;
                if (distance < min || distance > reach * 1.1f) continue;
                float ahead = Vector2.SignedAngle(aim, to) * turn;
                if (ahead < -LockPast || ahead > t.PhoneLockAngle) continue;
                if (Mathf.Abs(ahead) < best) { best = Mathf.Abs(ahead); bestDistance = distance; bestAhead = ahead; }
            }
            if (best == float.MaxValue) return aim;
            // Full strength over the first two thirds of LOCK ANGLE, fading out to its edge, and held a little past them: the hand
            // jumps 20 degrees or more a step, so the step that crosses them has to be locked too. Only as much as it's a swipe.
            float fade = bestAhead >= 0f
                ? 1f - Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(t.PhoneLockAngle * 0.66f, t.PhoneLockAngle, bestAhead))
                : 1f - Mathf.SmoothStep(0f, 1f, -bestAhead / LockPast);
            float want = Mathf.Min(bestDistance, reach);
            return aim / length * Mathf.Lerp(length, want, t.PhoneSlapLock * fade * swipe);
        }

        /// <summary>Just inside SlapCharacter.HandMoveStep's dead zone: the longest arm that doesn't walk.</summary>
        static float RestRadius(SlapCharacter character, TuningValues t)
        {
            var arm = character.Arm;
            float min = arm.MinReach * character.SizeScale;
            float max = Mathf.Max(arm.MaxReach * character.SizeScale, min + 0.5f); // as HandMoveStep has it for a phone
            return min + (max - min) * t.HandMoveDeadZone * 0.9f;
        }
    }
}
