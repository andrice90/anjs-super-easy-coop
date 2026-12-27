using System.Collections.Generic;
using EasyCoop;

namespace DiceParty
{
    /// <summary>
    /// A small turn-based co-op game, as an example of rules that run the same on every PC: roll five dice, keep the ones you
    /// like, hit the giant with the total. Everything it knows comes from the seed and the moves. No engine, clock or device.
    /// </summary>
    public sealed class DiceRules
    {
        public const int Dice = 5, Rolls = 3;

        public sealed class Player
        {
            public int Seat;
            public readonly int[] Faces = new int[Dice];
            public readonly bool[] Kept = new bool[Dice];
            public int RollsLeft = Rolls;
        }

        public readonly List<Player> Party = new List<Player>();
        public int GiantHealth, GiantMax, PartyHealth, PartyMax, Turn, Round;
        public string Last = "";
        public bool Over => GiantHealth <= 0 || PartyHealth <= 0 || Party.Count == 0;
        public bool Won => GiantHealth <= 0;

        readonly CoopSession session;
        CoopRandom random = new CoopRandom(1);

        public DiceRules(CoopSession session)
        {
            this.session = session;
            session.Commands.Reset += Reset;
            session.Commands.Apply += Apply;
            session.Commands.StateHash = Hash;
        }

        void Reset(uint seed)
        {
            random = new CoopRandom(seed);
            Party.Clear();
            foreach (int seat in session.StartSeats) Party.Add(new Player { Seat = seat }); // not the seats here now: a late joiner replays the start
            Turn = 0;
            Round = 1;
            GiantHealth = GiantMax = (int)(60 * session.Config.Scale("enemyHealth", Party.Count));
            PartyHealth = PartyMax = 40;
            Last = "THE GIANT WAKES UP!";
            Show();
        }

        void Apply(CoopCommand c)
        {
            if (c.Kind == CoopSession.JoinMove) Party.Add(new Player { Seat = c.Seat });
            else if (c.Kind == CoopSession.LeaveMove) Leave(c.Seat);
            else if (!Over && Current.Seat == c.Seat) Play(Current, c);
            Show();
            if (Over && session.Phase == CoopPhase.Playing) session.EndGame(Won ? "VICTORY!" : "THE GIANT WINS"); // only the host's counts
        }

        public Player Current => Party[Turn];

        void Leave(int seat)
        {
            int i = Party.FindIndex(p => p.Seat == seat);
            if (i < 0) return;
            Party.RemoveAt(i);
            if (i < Turn) Turn--;
            else if (Turn >= Party.Count) EndRound();
        }

        void Play(Player p, CoopCommand c)
        {
            switch (c.Kind)
            {
                case "roll":
                    if (p.RollsLeft <= 0) return;
                    p.RollsLeft--;
                    for (int d = 0; d < Dice; d++) if (!p.Kept[d]) p.Faces[d] = random.Range(1, 7);
                    break;
                case "keep":
                    if (c.A < 0 || c.A >= Dice || p.Faces[c.A] == 0) return;
                    p.Kept[c.A] = !p.Kept[c.A];
                    break;
                case "hit":
                    if (p.Faces[0] == 0) return;
                    int damage = Damage(p);
                    GiantHealth -= damage;
                    Last = Name(p.Seat) + " HITS FOR " + damage;
                    Turn++;
                    if (GiantHealth > 0 && Turn >= Party.Count) EndRound();
                    break;
            }
        }

        /// <summary>The faces added up, and doubled for three of a kind.</summary>
        public static int Damage(Player p)
        {
            var count = new int[7];
            int sum = 0;
            bool triple = false;
            foreach (int f in p.Faces) { sum += f; triple |= ++count[f] >= 3 && f > 0; }
            return triple ? sum * 2 : sum;
        }

        void EndRound()
        {
            Turn = 0;
            Round++;
            foreach (var p in Party)
            {
                p.RollsLeft = Rolls;
                for (int d = 0; d < Dice; d++) { p.Faces[d] = 0; p.Kept[d] = false; }
            }
            if (Party.Count == 0) return;
            int blow = random.Range(4, 11);
            PartyHealth -= blow;
            Last += ". THE GIANT HITS BACK FOR " + blow;
        }

        /// <summary>Fill in every player's own screen. Phones, pads and the PC's turn panel all draw from this.</summary>
        void Show()
        {
            foreach (var p in Party)
            {
                var seat = session.Seats.Find(p.Seat);
                if (seat == null) continue; // left since, in a replay
                var v = seat.View;
                v.Clear();
                v.Stat("GIANT", GiantHealth > 0 ? GiantHealth : 0);
                v.Stat("PARTY", PartyHealth > 0 ? PartyHealth : 0);
                v.Text = Last;
                if (Over) continue;
                v.YourTurn = p == Current;
                v.Title = v.YourTurn ? "YOUR TURN" : Name(Current.Seat) + "'S TURN";
                if (!v.YourTurn) continue;
                bool rolled = p.Faces[0] > 0;
                if (rolled)
                    for (int d = 0; d < Dice; d++)
                        v.Choices.Add(new SeatChoice(p.Faces[d].ToString(), "keep", d) { Selected = p.Kept[d], Style = "die" });
                v.Choices.Add(new SeatChoice(rolled ? "ROLL AGAIN (" + p.RollsLeft + ")" : "ROLL", "roll") { Disabled = p.RollsLeft == 0, Style = "big" });
                if (rolled) v.Choices.Add(new SeatChoice("HIT FOR " + Damage(p), "hit") { Style = "go" });
            }
        }

        string Name(int seat)
        {
            var s = session.Seats.Find(seat);
            return s != null ? s.Name : "SOMEONE";
        }

        uint Hash()
        {
            var h = new CoopHash().Add(GiantHealth).Add(PartyHealth).Add(Turn).Add(Round).Add((int)random.Hash());
            foreach (var p in Party)
            {
                h = h.Add(p.Seat).Add(p.RollsLeft);
                for (int d = 0; d < Dice; d++) h = h.Add(p.Faces[d] * 2 + (p.Kept[d] ? 1 : 0));
            }
            return h.Value;
        }
    }
}
