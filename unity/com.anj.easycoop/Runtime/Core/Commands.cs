using System;
using System.Collections.Generic;

namespace EasyCoop
{
    /// <summary>One move in a turn-based game: who, what, and up to two numbers.</summary>
    public struct CoopCommand
    {
        /// <summary>Its place in the game's one order, from 1. Given by the host.</summary>
        public int Seq;
        /// <summary>The seat that made it. 0 for the host's own (an enemy acts, time's up).</summary>
        public int Seat;
        public string Kind;
        public int A, B;

        public CoopCommand(int seat, string kind, int a = 0, int b = 0)
        {
            Seq = 0; Seat = seat; Kind = kind; A = a; B = b;
        }

        public override string ToString() => $"#{Seq} seat {Seat} {Kind} {A} {B}";
    }

    /// <summary>
    /// The host-ordered stream of moves (from Dice Dragons). Every PC runs the same rules from the same seed and applies the same
    /// moves in the same order, so they all reach the same state and only a few bytes per move travel.
    ///
    /// The log is kept for the whole game: someone who joins late or drifts apart is given the seed and the log and replays it.
    /// That needs two things from the rules: Reset must put them back to the start for a seed, and nothing in them may read the
    /// clock, the engine's random or unordered collections.
    /// </summary>
    public sealed class CommandStream
    {
        internal readonly List<CoopCommand> Log = new List<CoopCommand>();
        /// <summary>Host only: every move of this game so far (save it with the Seed, and Reset plus Apply is a replay).</summary>
        public IReadOnlyList<CoopCommand> Moves => Log;
        readonly Queue<CoopCommand> arrived = new Queue<CoopCommand>();
        int expected = 1;

        /// <summary>Put the rules back to the start of a game with this seed. Runs at every start, late join and resync.</summary>
        public event Action<uint> Reset;
        /// <summary>Apply one move. Runs on every PC in the same order.</summary>
        public event Action<CoopCommand> Apply;
        /// <summary>
        /// Host only: may this move be made now? Without one, a move counts only while it's one of the choices on that seat's
        /// screen (SeatView).
        /// </summary>
        public Func<CoopCommand, bool> Validate;
        /// <summary>A hash of the rules' state (see CoopHash). With one set, PCs that drift apart are noticed and put right.</summary>
        public Func<uint> StateHash;
        /// <summary>True while a joiner or a drifted PC replays the log: skip the animations.</summary>
        public bool Replaying { get; internal set; }

        public int LastSeq { get; private set; }

        internal void Restart(uint seed)
        {
            Log.Clear();
            arrived.Clear();
            expected = 1;
            LastSeq = 0;
            Reset?.Invoke(seed);
        }

        internal CoopCommand Stamp(CoopCommand c)
        {
            c.Seq = Log.Count + 1;
            Log.Add(c);
            return c;
        }

        internal void Arrive(CoopCommand c) => arrived.Enqueue(c);

        /// <summary>The next move, if it's here. A gap can't happen on a reliable link, so one is reported and asks for a resync.</summary>
        internal bool Next(out CoopCommand c, out bool gap)
        {
            gap = false;
            c = default;
            while (arrived.Count > 0)
            {
                c = arrived.Dequeue();
                if (c.Seq < expected) continue; // from before a resync
                if (c.Seq > expected) { gap = true; return false; }
                expected++;
                return true;
            }
            return false;
        }

        internal void Run(CoopCommand c)
        {
            LastSeq = c.Seq;
            Apply?.Invoke(c);
        }
    }

    /// <summary>A question put to every human player. Most votes wins, a tie goes to chance, and time's up counts what's in.</summary>
    public sealed class CoopVote
    {
        public string Title = "";
        public readonly List<string> Options = new List<string>();
        internal readonly Dictionary<int, int> Cast = new Dictionary<int, int>();
        public double EndsAt { get; internal set; }

        public int VotesFor(int option)
        {
            int n = 0;
            foreach (var v in Cast.Values) if (v == option) n++;
            return n;
        }

        public int VoteOf(int seat) => Cast.TryGetValue(seat, out int v) ? v : -1;

        internal int Winner(CoopRandom random)
        {
            int best = -1;
            var tied = new List<int>();
            for (int i = 0; i < Options.Count; i++)
            {
                int n = VotesFor(i);
                if (n > best) { best = n; tied.Clear(); }
                if (n == best) tied.Add(i);
            }
            return tied.Count == 0 ? -1 : tied[random.Range(0, tied.Count)];
        }
    }
}
