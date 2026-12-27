using System.Diagnostics;

namespace SlapSoccer.Net
{
    /// <summary>
    /// What one phone's touchpad has said since the character last looked. Written by the socket thread, read in FixedUpdate.
    /// Outlives a dropped socket, so a phone coming back after a lock screen keeps its player.
    /// </summary>
    public sealed class PhoneControl
    {
        public const byte FingerDown = 1, KickHeld = 2, Tapped = 4;

        readonly object gate = new object();
        readonly Stopwatch clock = Stopwatch.StartNew();
        float dx, dy;
        /// <summary>
        /// Sideways movement since the minigames last looked, one entry per stroke (a new one each time it turns round). Not one sum:
        /// a Wi-Fi stall delivers a burst of messages at once, and summed, a burst of left-right swiping cancelled itself out to
        /// nearly nothing (the siege playtest: the phone fighter stopped slapping for a while and was overrun).
        /// </summary>
        readonly System.Collections.Generic.List<float> strokes = new System.Collections.Generic.List<float>();
        const int MaxStrokes = 64;
        byte flags;
        bool tapped;
        double lastFeed = double.NegativeInfinity;

        public void Feed(float dxPixels, float dyPixels, byte newFlags)
        {
            lock (gate)
            {
                dx += dxPixels;
                dy += dyPixels;
                if (dxPixels != 0f)
                {
                    int last = strokes.Count - 1;
                    if (last >= 0 && (strokes[last] > 0f) == (dxPixels > 0f)) strokes[last] += dxPixels;
                    else if (strokes.Count < MaxStrokes) strokes.Add(dxPixels);
                    else strokes[last] += dxPixels; // nobody's read them in ages: fold the rest into the last
                }
                flags = newFlags;
                // A tap, or a kick press that may be over before the next physics step reads it.
                tapped |= (newFlags & (Tapped | KickHeld)) != 0;
                lastFeed = clock.Elapsed.TotalSeconds;
            }
        }

        /// <summary>
        /// Sideways movement since the last call, for the minigames, stroke by stroke in order (into is cleared first). Separate from
        /// Take, since a character may not be reading that then.
        /// </summary>
        public void TakeSwings(System.Collections.Generic.List<float> into)
        {
            into.Clear();
            lock (gate)
            {
                into.AddRange(strokes);
                strokes.Clear();
            }
        }

        /// <summary>The movement since the last call, the buttons right now, and how long ago the phone was last heard.</summary>
        public void Take(out float dxPixels, out float dyPixels, out bool finger, out bool kick, out bool tap, out float silentSeconds)
        {
            lock (gate)
            {
                dxPixels = dx;
                dyPixels = dy;
                finger = (flags & FingerDown) != 0;
                kick = (flags & KickHeld) != 0;
                tap = tapped;
                silentSeconds = (float)(clock.Elapsed.TotalSeconds - lastFeed);
                dx = dy = 0f;
                tapped = false;
            }
        }
    }
}
