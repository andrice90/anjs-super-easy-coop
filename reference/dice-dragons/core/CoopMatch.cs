using System;
using System.Collections.Generic;

namespace DiceDragons.Core
{
    /// <summary>Pass ends a turn that NO DICE spent (the host sends it once the bust has been seen).</summary>
    /// <summary>Leave: a player dropped out mid-fight (the host stamps it, so every PC skips their turns from the same point).</summary>
    public enum CoopCommandKind : byte { Toggle, Roll, Bank, Target, Item, EnemyAct, Pass, Leave, Friendship }

    /// <summary>
    /// One input in a co-op fight (COOP_PLAN §6): a player's tap, or the host's turn keeping. Every seat
    /// (local mouse, phone, Steam peer, bot) sends these to the host; the host stamps seq and applies them in order,
    /// and Steam peers apply the same stream, so every PC reaches the same dice and the same fight.
    /// </summary>
    [Serializable]
    public struct CoopCommand
    {
        public int seq;
        public CoopCommandKind kind;
        /// <summary>Party index of the hero (for EnemyAct: -1).</summary>
        public int hero;
        /// <summary>Die for Toggle, enemy for Target and EnemyAct.</summary>
        public int arg;

        public CoopCommand(CoopCommandKind kind, int hero, int arg = 0)
        {
            seq = 0;
            this.kind = kind;
            this.hero = hero;
            this.arg = arg;
        }

        public override string ToString() { return "#" + seq + " " + kind + " h" + hero + " " + arg; }
    }

    /// <summary>What applying one command did, for the screen and the phones.</summary>
    public sealed class CoopOutcome
    {
        public CoopCommand command;
        /// <summary>False when the command didn't fit the moment and changed nothing.</summary>
        public bool applied;
        /// <summary>The bank or enemy act's log (empty for taps that only change a hand).</summary>
        public List<CombatEvent> events = new List<CombatEvent>();
        public bool rolled, farkled, mulligan, luckyStrike;
        /// <summary>A bank that was an ULTIMATE (or a Lucky Strike); move is the hero's big move, null for a Lucky Strike.</summary>
        public bool hugePlay;
        public BigMove move;
        /// <summary>A bank that arrived after the last enemy fell (the phone says TOO LATE!).</summary>
        public bool tooLate;
        /// <summary>Hot Dice after this pick (every die scored).</summary>
        public bool hotDice;
        /// <summary>The command came from a player whose turn it isn't (it changed nothing).</summary>
        public bool notYourTurn;
        /// <summary>This command ended the round: the enemies acted (their events follow the hero's in events).</summary>
        public bool enemyRound;
        /// <summary>The turn moved on to another hero (or round).</summary>
        public bool turnChanged;
        /// <summary>FRIENDSHIP (the hidden emote ultimate): each slam's log, in order; events holds them all.</summary>
        public List<List<CombatEvent>> slams;
    }

    /// <summary>
    /// A co-op fight driven by an ordered command stream (COOP_PLAN §6). Owns nothing but the rules: the host feeds it
    /// commands and plays the outcomes; it never reads a clock, so the same stream always gives the same fight.
    ///
    /// True turn-based (Andrew, Nov 13: the async version was too hectic with several people): each hero in party
    /// order takes a turn (rolls and banks, which resolves at once, or busts on NO DICE and passes), and after the
    /// last one the enemies act, then a new round starts with the first hero. Only the hero whose turn it is can roll,
    /// pick, bank or use the Lucky Die (which the party shares: the first to use it uses it up for everyone).
    /// </summary>
    public sealed class CoopMatch
    {
        readonly Combat combat;
        readonly List<int> contentHero = new List<int>();
        readonly IList<IList<BigMove>> moves;
        int turn, round = 1, turnId = 1;
        /// <summary>The hero whose action ended the fight, -1 if the enemies' round did (or it isn't over).</summary>
        int endedBy = -1;

        /// <summary>The party index whose turn it is.</summary>
        public int Turn { get { return turn; } }
        /// <summary>Counts up each time a turn starts (phones blink YOUR TURN when it changes to theirs).</summary>
        public int TurnId { get { return turnId; } }
        public int Round { get { return round; } }
        readonly int[] nextMove;
        readonly List<int> target = new List<int>();
        int lastSeq;

        public Combat Combat { get { return combat; } }
        /// <summary>The last applied command's seq.</summary>
        public int LastSeq { get { return lastSeq; } }

        /// <param name="contentHero">For each party index, which hero of the content it is (its big moves).</param>
        /// <param name="moves">Each content hero's big moves, in rotation order.</param>
        /// <param name="nextMove">Each content hero's next big move; it belongs to the run and moves on here.</param>
        /// <param name="firstTurn">
        /// The party index that plays first: turns rotate through the whole party across fights (Andrew, Nov 14), so a
        /// fight that ended before the last player's turn starts the next one with the player after the last to act.
        /// </param>
        public CoopMatch(Combat combat, int[] contentHero, IList<IList<BigMove>> moves, int[] nextMove, int firstTurn = 0)
        {
            this.combat = combat ?? throw new ArgumentNullException(nameof(combat));
            if (!combat.IsCoop) throw new ArgumentException("CoopMatch needs a co-op Combat (CombatSetup.coop).");
            for (int i = 0; i < combat.Party.Count; i++) this.contentHero.Add(contentHero != null && i < contentHero.Length ? contentHero[i] : i);
            this.moves = moves ?? new List<IList<BigMove>>();
            this.nextMove = nextMove ?? new int[Math.Max(1, this.moves.Count)];
            int first = Math.Max(0, combat.FirstLivingEnemy);
            for (int i = 0; i < combat.Party.Count; i++) target.Add(first);
            turn = FirstActive(firstTurn);
        }

        /// <summary>This hero takes turns: in the fight (not away) and standing.</summary>
        bool Plays(int hero)
        {
            return hero >= 0 && hero < combat.Party.Count && combat.Party[hero].Alive && !combat.Party[hero].Away;
        }

        /// <summary>The first hero from this index on (wrapping round) who takes turns; the index itself if none does.</summary>
        int FirstActive(int from)
        {
            int n = combat.Party.Count;
            if (n == 0) return 0;
            from = ((from % n) + n) % n;
            for (int k = 0; k < n; k++)
            {
                int i = (from + k) % n;
                if (Plays(i)) return i;
            }
            return from;
        }

        /// <summary>
        /// Once the fight is over: the party index who should start the next fight (the one after whoever ended
        /// this one; after an enemies' round, the round's first). Map it to a seat: the party can change in between.
        /// </summary>
        public int NextFirstTurn
        {
            get { return endedBy >= 0 ? FirstActive(endedBy + 1) : FirstActive(turn); }
        }

        /// <summary>
        /// Drop in (Andrew, Nov 14): a new player's hero joins at the end of the turn queue, so they play once everyone
        /// before them this round has. The host calls it between moves. Returns the new party index.
        /// </summary>
        public int Join(HeroData data, int charge, int contentHeroIndex)
        {
            int h = combat.AddCoopHero(data, charge);
            contentHero.Add(contentHeroIndex);
            target.Add(Math.Max(0, combat.FirstLivingEnemy));
            return h;
        }

        /// <summary>The enemy this hero's basic attacks aim at (a living one).</summary>
        public int Target(int hero)
        {
            if (hero < 0 || hero >= target.Count) return combat.FirstLivingEnemy;
            int t = target[hero];
            if (t < 0 || t >= combat.Enemies.Count || !combat.Enemies[t].Alive) t = target[hero] = Math.Max(0, combat.FirstLivingEnemy);
            return t;
        }

        /// <summary>The content hero behind this party index.</summary>
        public int ContentHero(int hero) { return hero >= 0 && hero < contentHero.Count ? contentHero[hero] : hero; }

        /// <summary>The big move this hero casts on their next Ultimate, or null.</summary>
        public BigMove NextMove(int hero)
        {
            int c = ContentHero(hero);
            if (c < 0 || c >= moves.Count || moves[c] == null || moves[c].Count == 0) return null;
            return moves[c][nextMove[c] % moves[c].Count];
        }

        public CoopOutcome Apply(CoopCommand cmd)
        {
            var o = new CoopOutcome { command = cmd };
            if (cmd.seq > lastSeq) lastSeq = cmd.seq;
            ApplyInner(cmd, o);
            if (o.applied && combat.Phase != CombatPhase.Planning && endedBy < 0 && cmd.kind != CoopCommandKind.EnemyAct && !o.enemyRound) endedBy = cmd.hero;
            return o;
        }

        void ApplyInner(CoopCommand cmd, CoopOutcome o)
        {
            if (combat.Phase != CombatPhase.Planning)
            {
                o.tooLate = cmd.kind == CoopCommandKind.Bank;
                return;
            }
            if (cmd.kind == CoopCommandKind.EnemyAct)
            {
                o.events = combat.EnemyAct(cmd.arg);
                o.applied = o.events.Count > 0;
                return;
            }
            if (cmd.kind == CoopCommandKind.Friendship)
            {
                // The hidden ultimate (every waiting player held up the same emote): hero is whose turn it was, arg the
                // emoting players' party indices as bits (for the show). It doesn't touch the turn.
                o.slams = combat.Friendship(Math.Max(0, cmd.hero));
                foreach (List<CombatEvent> slam in o.slams) o.events.AddRange(slam);
                o.applied = true;
                return;
            }
            int h = cmd.hero;
            if (h < 0 || h >= combat.Party.Count || !combat.Party[h].Alive) return;
            if (cmd.kind == CoopCommandKind.Leave)
            {
                // Drop out: their turns are skipped from here on; if it was their turn, it moves on now.
                if (combat.Party[h].Away) return;
                combat.SetAway(h, true);
                o.applied = true;
                if (h == turn) EndTurn(o);
                return;
            }
            if (combat.Party[h].Away) return;
            TurnHand hand = combat.Party[h].Hand;
            // Aiming is anyone's business at any time; everything else waits for your turn.
            if (cmd.kind != CoopCommandKind.Target && h != turn)
            {
                o.notYourTurn = true;
                return;
            }
            switch (cmd.kind)
            {
                case CoopCommandKind.Toggle:
                    o.applied = combat.ToggleSelect(h, cmd.arg);
                    o.hotDice = o.applied && hand.WouldBeHotDice;
                    break;
                case CoopCommandKind.Target:
                    if (cmd.arg >= 0 && cmd.arg < combat.Enemies.Count && combat.Enemies[cmd.arg].Alive)
                    {
                        target[h] = cmd.arg;
                        o.applied = true;
                    }
                    break;
                case CoopCommandKind.Item:
                    if (combat.CanUseLuckyDie(h))
                    {
                        combat.UseLuckyDie(h);
                        o.applied = o.luckyStrike = true;
                    }
                    break;
                case CoopCommandKind.Roll:
                    Roll(h, hand, o);
                    break;
                case CoopCommandKind.Bank:
                    Bank(h, hand, o);
                    if (o.applied) EndTurn(o);
                    break;
                case CoopCommandKind.Pass:
                    // NO DICE spent the turn: the skip resolves (the meter's chargeOnFarkle), and the turn moves on.
                    if (hand.Phase != HandPhase.Farkled) break;
                    o.events.AddRange(combat.Bank(h, ActionKind.None));
                    o.applied = true;
                    EndTurn(o);
                    break;
            }
            return;
        }

        /// <summary>The next hero's turn; after the last one, the enemies act and a new round starts.</summary>
        void EndTurn(CoopOutcome o)
        {
            if (combat.Phase != CombatPhase.Planning) return;
            o.turnChanged = true;
            turnId++;
            int next = turn + 1;
            while (next < combat.Party.Count && !Plays(next)) next++;
            if (next < combat.Party.Count)
            {
                turn = next;
                return;
            }
            o.enemyRound = true;
            for (int e = 0; e < combat.Enemies.Count && combat.Phase == CombatPhase.Planning; e++)
                if (combat.Enemies[e].Alive) o.events.AddRange(combat.EnemyAct(e));
            round++;
            turn = FirstActive(0);
        }

        void Roll(int h, TurnHand hand, CoopOutcome o)
        {
            // NO DICE ends the turn (a Pass), so there is no rolling on from a bust.
            if (combat.Phase != CombatPhase.Planning || !hand.CanRoll) return;
            combat.Roll(h);
            o.applied = o.rolled = true;
            while (hand.Phase == HandPhase.Farkled && combat.CanMulligan(h))
            {
                combat.Mulligan(h);
                o.mulligan = true;
            }
            o.farkled = hand.Phase == HandPhase.Farkled;
            o.luckyStrike = hand.Phase == HandPhase.LuckyStrike;
        }

        void Bank(int h, TurnHand hand, CoopOutcome o)
        {
            int aim = Target(h);
            if (hand.Phase == HandPhase.LuckyStrike)
            {
                o.events = combat.Bank(h, ActionKind.LuckyStrike, aim, null);
                o.applied = o.hugePlay = o.luckyStrike = true;
                return;
            }
            if (combat.HugePlayReady(h))
            {
                // Each player's Huge Play is their own hero's next big move (Andrew): no card pick in co-op.
                BigMove move = NextMove(h);
                int c = ContentHero(h);
                if (move != null) nextMove[c] = (nextMove[c] + 1) % moves[c].Count;
                o.move = move;
                o.events = combat.Bank(h, ActionKind.Ultimate, aim, move);
                o.applied = o.hugePlay = true;
                return;
            }
            if (!combat.Unlocked(h).Contains(ActionKind.Attack)) return;
            o.events = combat.Bank(h, ActionKind.Attack, aim);
            o.applied = true;
        }

        /// <summary>A hash of the fight's state, to catch a desync between PCs (COOP_PLAN §6).</summary>
        public uint Hash()
        {
            uint h = 2166136261;
            Mix(ref h, (int)combat.Phase);
            Mix(ref h, turn);
            Mix(ref h, round);
            Mix(ref h, combat.PartyHp);
            Mix(ref h, combat.PartyBlock);
            Mix(ref h, combat.LuckyDice);
            for (int e = 0; e < combat.Enemies.Count; e++)
            {
                EnemyState en = combat.Enemies[e];
                Mix(ref h, en.Hp);
                Mix(ref h, en.Block);
                Mix(ref h, en.PatternIndex);
                Mix(ref h, en.PhaseIndex);
            }
            for (int i = 0; i < combat.Party.Count; i++)
            {
                HeroState p = combat.Party[i];
                Mix(ref h, p.Charge);
                Mix(ref h, (int)p.Hand.Phase);
                Mix(ref h, p.Away ? 1 : 0);
                for (int d = 0; d < TurnHand.DiceCount; d++)
                {
                    Mix(ref h, p.Hand.Faces[d]);
                    Mix(ref h, (p.Hand.Kept[d] ? 1 : 0) | (p.Hand.Selected[d] ? 2 : 0));
                }
            }
            return h;
        }

        static void Mix(ref uint h, int value)
        {
            unchecked
            {
                h ^= (uint)value;
                h *= 16777619;
            }
        }
    }
}
