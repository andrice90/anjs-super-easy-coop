using System.Collections.Generic;
using UnityEngine;

namespace DiceDragons
{
    /// <summary>
    /// Multiplayer votes (Andrew, Nov 13: the difficulty and the shop "should both be a vote in multiplayer mode. The
    /// one with the most votes, or random if a tie, gets chosen."). Every human seat votes (phones, this PC's seat, Steam
    /// players); bots don't. The host counts: when everyone has voted, Result() is the most voted option, a tie picked
    /// at random. Phones see the vote in their state (CouchDirector); Steam clients send theirs to the host.
    /// </summary>
    public static class CoopVote
    {
        public sealed class Option
        {
            public string name, blurb;
            public Color color;
            public bool off;
        }

        public static string Kind = "";
        public static string Title = "";
        public static readonly List<Option> Options = new List<Option>();
        static readonly Dictionary<int, int> votes = new Dictionary<int, int>();
        /// <summary>Counts up on every change, so screens and phones know to refresh.</summary>
        public static int Version;

        public static bool Open { get { return Options.Count > 0; } }

        /// <summary>A multiplayer run with at least one human seat: picks are votes.</summary>
        public static bool Wanted
        {
            get { return CoopSession.Active && Voters > 0; }
        }

        public static void Begin(string kind, string title, IList<Option> options)
        {
            Kind = kind;
            Title = title;
            Options.Clear();
            Options.AddRange(options);
            votes.Clear();
            Version++;
        }

        public static void End()
        {
            Kind = "";
            Title = "";
            Options.Clear();
            votes.Clear();
            Version++;
        }

        /// <summary>A seat's vote (again to change it). Ignored for bots, unknown seats and options that can't be picked.</summary>
        public static void Cast(int seat, int option)
        {
            Seat s = CoopSession.Find(seat);
            if (!Open || s == null || s.source == SeatSource.Bot || option < 0 || option >= Options.Count || Options[option].off) return;
            int was;
            if (votes.TryGetValue(seat, out was) && was == option) return;
            votes[seat] = option;
            Version++;
        }

        public static int VoteOf(int seat)
        {
            int v;
            return votes.TryGetValue(seat, out v) ? v : -1;
        }

        public static int Count(int option)
        {
            int n = 0;
            foreach (int v in votes.Values) if (v == option) n++;
            return n;
        }

        /// <summary>Human seats here now (phones and Steam players who dropped out don't hold the vote up).</summary>
        public static int Voters
        {
            get
            {
                int n = 0;
                foreach (Seat s in CoopSession.Seats)
                    if (s.hero >= 0 && s.source != SeatSource.Bot && s.here && !s.gone) n++;
                return n;
            }
        }

        public static int Voted
        {
            get
            {
                int n = 0;
                foreach (Seat s in CoopSession.Seats)
                    if (s.hero >= 0 && s.source != SeatSource.Bot && s.here && !s.gone && votes.ContainsKey(s.id)) n++;
                return n;
            }
        }

        public static bool AllVoted { get { return Open && Voters > 0 && Voted >= Voters; } }

        /// <summary>The most voted option; a tie is picked at random (host only: it sends the pick to everyone).</summary>
        public static int Result()
        {
            int best = -1;
            var top = new List<int>();
            for (int i = 0; i < Options.Count; i++)
            {
                int c = Count(i);
                if (c > best) { best = c; top.Clear(); }
                if (c == best) top.Add(i);
            }
            return top.Count == 0 ? 0 : top[Random.Range(0, top.Count)];
        }

        /// <summary>A Steam client's way to learn the host's pick (a beat), polled by the pickers; -1 until it comes.</summary>
        public static System.Func<int> External;

        /// <summary>
        /// This PC picked option `option` on a card screen: it is this PC's seat's vote (sent to the host from a Steam
        /// client). True when there is no seat here and this is the host (the couch TV): then the click decides.
        /// </summary>
        public static bool LocalPick(int option)
        {
            Seat ls = LocalSeat();
            if (ls != null)
            {
                Cast(ls.id, option);
                if (CoopSession.IsClient) CoopSession.Net.SendVote(ls.id, option);
                return false;
            }
            return CoopSession.IsHost;
        }

        /// <summary>The decided option once there is one: everyone voted (host), or the host's pick arrived (client). Else -1.</summary>
        public static int Decided()
        {
            if (CoopSession.IsHost) return AllVoted ? Result() : -1;
            return External != null ? External() : -1;
        }

        /// <summary>"2 VOTES" for a card, "" for none.</summary>
        public static string Badge(int option)
        {
            int c = Count(option);
            return c <= 0 ? "" : c == 1 ? "1 VOTE" : c + " VOTES";
        }

        /// <summary>This PC's own seat (its mouse and keyboard vote), or null for the couch TV.</summary>
        public static Seat LocalSeat()
        {
            foreach (Seat s in CoopSession.Seats)
                if (s.source == SeatSource.Local && s.hero >= 0) return s;
            return null;
        }
    }
}
