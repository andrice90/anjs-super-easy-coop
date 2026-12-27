using System.Collections.Generic;
using UnityEngine;

namespace DiceDragons
{
    /// <summary>
    /// Co-op emotes (Andrew, Nov 14, after Slap Soccer's spectator emote feed): Kenney's five pixel emotes (Zz, the red
    /// !, the angry face, HAHA, the heart; Emotes pack, pixel style 1, CC0). A player waiting on the others presses one
    /// on their phone or beside this PC's dice tray; their hero holds it up as a sign for 2 s (EmoteSign), one at a
    /// time. The host checks who's asking and relays (online the sender's own shows at once, like Slap Soccer); the
    /// director shows them and watches for FRIENDSHIP (every waiting player holding up the same one).
    /// </summary>
    public static class CoopEmotes
    {
        public static readonly string[] Names = { "emote_sleeps", "emote_exclamation", "emote_faceAngry", "emote_laugh", "emote_heart" };
        public const int Count = 5;
        /// <summary>Server cap per player (Slap Soccer let 20 a second through; one sign at a time needs far fewer).</summary>
        const float MinGap = 0.12f;

        static readonly Sprite[] sprites = new Sprite[Count];
        static readonly Dictionary<int, float> lastAt = new Dictionary<int, float>();

        /// <summary>Set by the director during a co-op fight: show this seat's emote (every PC). Null between fights.</summary>
        public static System.Action<Seat, int> Shown;

        public static Sprite SpriteFor(int kind)
        {
            if (kind < 0 || kind >= Count) return null;
            if (sprites[kind] != null) return sprites[kind];
            Sprite s = Resources.Load<Sprite>("Emotes/" + Names[kind]);
            if (s == null)
            {
                Texture2D tex = Resources.Load<Texture2D>("Emotes/" + Names[kind]);
                if (tex != null)
                {
                    tex.filterMode = FilterMode.Point;
                    s = Sprite.Create(tex, new Rect(0, 0, tex.width, tex.height), new Vector2(0.5f, 0.5f), 16f);
                }
            }
            sprites[kind] = s;
            return s;
        }

        /// <summary>A player on this machine pressed an emote: a phone (on the host) or this PC's own seat.</summary>
        public static void Press(Seat seat, int kind)
        {
            if (seat == null || kind < 0 || kind >= Count || Shown == null || seat.gone) return;
            ICoopNet net = CoopSession.Net;
            if (net != null && !net.IsHost)
            {
                // Online client: ours shows at once, the host relays it to everyone else.
                if (!Allowed(seat.id)) return;
                Shown(seat, kind);
                net.SendEmote(seat.id, kind);
                return;
            }
            Host(seat, kind);
        }

        /// <summary>Host: an emote from a seat it trusts (a phone, its own seat, a checked Steam peer): shown and relayed.</summary>
        public static void Host(Seat seat, int kind)
        {
            if (seat == null || kind < 0 || kind >= Count || Shown == null || seat.gone || !Allowed(seat.id)) return;
            Shown(seat, kind);
            ICoopNet net = CoopSession.Net;
            if (net != null && net.IsHost) net.SendEmote(seat.id, kind);
        }

        /// <summary>Online client: the host relayed an emote (our own seat's already showed).</summary>
        public static void Relayed(int seatId, int kind)
        {
            Seat seat = CoopSession.Find(seatId);
            if (seat == null || seat.source == SeatSource.Local || kind < 0 || kind >= Count || Shown == null) return;
            Shown(seat, kind);
        }

        static bool Allowed(int seatId)
        {
            float now = GameClock.UnscaledTime, at;
            if (lastAt.TryGetValue(seatId, out at) && now - at < MinGap) return false;
            lastAt[seatId] = now;
            return true;
        }
    }
}
