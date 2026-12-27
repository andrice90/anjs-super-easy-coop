using System.Collections.Generic;
using DiceDragons.Core;
using NUnit.Framework;

namespace DiceDragons.Tests
{
    /// <summary>
    /// Co-op (COOP_PLAN §2, §3, §6): banks resolve at once in any order, enemies act on their timers, one shared
    /// pool, a meter per hero, ultimates take a share, and the same command stream always gives the same fight.
    /// </summary>
    public sealed class CoopTests
    {
        static readonly int[] Roll100 = { 1, 2, 3, 4, 6 };
        static readonly int[] Roll500 = { 5, 5, 5, 2, 3 };
        static readonly int[] RollHotDice = { 1, 1, 1, 5, 5 };
        static readonly int[] RollFarkle = { 2, 3, 4, 6, 6 };

        static EnemyMove Hit(int damage) { return new EnemyMove { id = "hit", intent = IntentKind.Attack, damage = damage }; }

        static EnemyData Enemy(int hp, params EnemyMove[] pattern)
        {
            var e = new EnemyData { id = "enemy", name = "Enemy", maxHp = hp };
            e.pattern.AddRange(pattern);
            return e;
        }

        static HeroData Hero(string id) { return new HeroData { id = id, name = id, maxHp = 60 }; }

        static CoopRow Row(int players) { return CoopScaling.DefaultRow(players); }

        static Combat Start(int players, int pool, DiceRules rules, int seed, params EnemyData[] enemies)
        {
            var setup = new CombatSetup { coop = Row(players), poolMaxHp = pool };
            for (int i = 0; i < players; i++) setup.heroes.Add(Hero("h" + i));
            setup.enemies.AddRange(enemies);
            return new Combat(setup, rules ?? new DiceRules(), new DiceRng(seed));
        }

        static void Pick(Combat c, int hero, int[] faces)
        {
            c.Party[hero].Hand.RollFixed(faces);
            c.Party[hero].Hand.SelectAllScoring();
        }

        [Test]
        public void EnemyHealthScalesWithTheParty()
        {
            Combat c = Start(3, 100, null, 1, Enemy(30, Hit(5)));
            Assert.AreEqual(90, c.Enemies[0].MaxHp);
            Assert.AreEqual(90, c.Enemies[0].Hp);
        }

        [Test]
        public void BanksResolveAtOnceInAnyOrder()
        {
            Combat c = Start(2, 100, null, 1, Enemy(100, Hit(5)));
            // Hero 1 banks before hero 0 has even rolled; nobody waits.
            Pick(c, 1, Roll500);
            List<CombatEvent> log = c.Bank(1, ActionKind.Attack);
            Assert.AreEqual(150, c.Enemies[0].Hp); // 200 max, 500 points / 10 = 50 damage
            Assert.IsTrue(log.Exists(e => e.kind == CombatEventKind.Damage && e.actor == 1));
            Assert.AreEqual(HandPhase.Ready, c.Party[1].Hand.Phase, "the hand starts over at once");
            Pick(c, 0, Roll100);
            c.Bank(0, ActionKind.Attack);
            Assert.AreEqual(140, c.Enemies[0].Hp);
            Assert.AreEqual(CombatPhase.Planning, c.Phase);
        }

        [Test]
        public void EnemiesHitTheSharedPool()
        {
            Combat c = Start(3, 120, null, 1, Enemy(30, Hit(7)));
            Assert.AreEqual(120, c.PartyHp);
            c.EnemyAct(0);
            Assert.AreEqual(113, c.PartyHp);
            for (int i = 0; i < 3; i++) Assert.AreEqual(113, c.Party[i].Hp, "every hero carries the pool");
        }

        [Test]
        public void TheBaronsStabPinsTheNextTurnAtOnceAndLastsTwoTurns()
        {
            // Playtest, Nov 25: in co-op the hands were already fresh when he stabbed, so the pin came a turn late.
            var stab = new EnemyMove { id = "stab", intent = IntentKind.Attack, damage = 2, pinDice = 1, pinTurns = 2 };
            Combat c = Start(2, 100, null, 1, Enemy(500, stab, Hit(1)));
            List<CombatEvent> log = c.EnemyAct(0);
            CombatEvent pin = log.Find(e => e.kind == CombatEventKind.DicePinned);
            Assert.IsNotNull(pin);
            TurnHand hand = c.Party[pin.target].Hand;
            Assert.AreEqual(1, hand.Pinned, "pinned for the very next turn");
            Assert.AreEqual(0, c.Party[1 - pin.target].Hand.Pinned, "only the hero he aimed at");

            Pick(c, pin.target, new[] { 1, 2, 3, 4 });
            c.Bank(pin.target, ActionKind.Attack);
            Assert.AreEqual(1, hand.Pinned, "still pinned on the second turn");

            Pick(c, pin.target, new[] { 1, 2, 3, 4 });
            log = c.Bank(pin.target, ActionKind.Attack);
            Assert.AreEqual(0, hand.Pinned, "the die is back on the third turn");
            Assert.IsTrue(log.Exists(e => e.kind == CombatEventKind.DicePinReleased));
        }

        [Test]
        public void PoolAtZeroLosesTogether()
        {
            Combat c = Start(2, 10, null, 1, Enemy(30, Hit(6)));
            c.EnemyAct(0);
            Assert.AreEqual(CombatPhase.Planning, c.Phase);
            List<CombatEvent> log = c.EnemyAct(0);
            Assert.AreEqual(CombatPhase.Lost, c.Phase);
            Assert.IsTrue(log.Exists(e => e.kind == CombatEventKind.Defeat));
        }

        [Test]
        public void EachHeroHasTheirOwnMeter()
        {
            var rules = new DiceRules { chargeMax = 1000 };
            Combat c = Start(2, 100, rules, 1, Enemy(500, Hit(1)));
            Pick(c, 0, Roll500);
            c.Bank(0, ActionKind.Attack);
            Assert.AreEqual(500, c.ChargeOf(0));
            Assert.AreEqual(0, c.ChargeOf(1));
            Pick(c, 0, Roll500);
            Assert.IsTrue(c.ChargeFull(0));
            Assert.IsFalse(c.HugePlayReady(1));
            // Hero 0 spends their own full meter; hero 1's stays.
            Pick(c, 1, Roll100);
            c.Bank(1, ActionKind.Attack);
            c.Bank(0, ActionKind.Ultimate);
            Assert.AreEqual(0, c.ChargeOf(0));
            Assert.AreEqual(100, c.ChargeOf(1));
        }

        [Test]
        public void UltimateTakesAShareInsteadOfClearing()
        {
            Combat c = Start(2, 100, null, 1, Enemy(50, Hit(1)), Enemy(50, Hit(1)));
            Pick(c, 0, RollHotDice);
            Assert.IsTrue(c.HugePlayReady(0));
            c.Bank(0, ActionKind.Ultimate);
            // 100 max each; 0.55 share + 1600 / 20 bonus = 55 + 80 = 135: both fall to this one.
            Assert.AreEqual(CombatPhase.Won, c.Phase);

            Combat d = Start(3, 100, null, 1, Enemy(200, Hit(1)));
            Pick(d, 0, RollHotDice);
            d.Bank(0, ActionKind.Ultimate);
            // 600 max; 0.4 share = 240, + 1600 / 20 = 80: 320.
            Assert.AreEqual(280, d.Enemies[0].Hp);
            Assert.AreEqual(CombatPhase.Planning, d.Phase);
        }

        [Test]
        public void BankAfterTheLastEnemyFallsIsTooLate()
        {
            Combat c = Start(2, 100, null, 1, Enemy(5, Hit(1)));
            Pick(c, 0, Roll500);
            Pick(c, 1, Roll500);
            c.Bank(0, ActionKind.Attack);
            Assert.AreEqual(CombatPhase.Won, c.Phase);
            Assert.AreEqual(0, c.Bank(1, ActionKind.Attack).Count);
        }

        [Test]
        public void FarklePassesTheTurn()
        {
            Combat c = Start(2, 100, null, 1, Enemy(100, Hit(1)));
            var match = new CoopMatch(c, new[] { 0, 1 }, null, null);
            c.Party[0].Hand.RollFixed(RollFarkle);
            Assert.AreEqual(HandPhase.Farkled, c.Party[0].Hand.Phase);
            Assert.IsFalse(match.Apply(new CoopCommand(CoopCommandKind.Roll, 0)).applied, "no rolling on from a bust");
            CoopOutcome o = match.Apply(new CoopCommand(CoopCommandKind.Pass, 0));
            Assert.IsTrue(o.applied);
            Assert.IsTrue(o.events.Exists(e => e.kind == CombatEventKind.HeroSkip));
            Assert.AreEqual(1, match.Turn);
            Assert.AreEqual(HandPhase.Ready, c.Party[0].Hand.Phase);
        }

        [Test]
        public void OnlyThePlayerWhoseTurnItIsCanPlay()
        {
            Combat c = Start(2, 100, null, 1, Enemy(100, Hit(4)));
            var match = new CoopMatch(c, new[] { 0, 1 }, null, null);
            CoopOutcome early = match.Apply(new CoopCommand(CoopCommandKind.Roll, 1));
            Assert.IsTrue(early.notYourTurn);
            Assert.AreEqual(HandPhase.Ready, c.Party[1].Hand.Phase);
            Assert.IsTrue(match.Apply(new CoopCommand(CoopCommandKind.Target, 1, 0)).applied, "aiming is allowed any time");

            Pick(c, 0, Roll500);
            CoopOutcome first = match.Apply(new CoopCommand(CoopCommandKind.Bank, 0));
            Assert.IsTrue(first.applied && first.turnChanged && !first.enemyRound);
            Assert.AreEqual(1, match.Turn);
            Assert.AreEqual(100, c.PartyHp, "enemies wait for the end of the round");

            Pick(c, 1, Roll100);
            CoopOutcome last = match.Apply(new CoopCommand(CoopCommandKind.Bank, 1));
            Assert.IsTrue(last.enemyRound);
            Assert.IsTrue(last.events.Exists(e => e.kind == CombatEventKind.EnemyMove));
            Assert.AreEqual(96, c.PartyHp);
            Assert.AreEqual(0, match.Turn);
            Assert.AreEqual(2, match.Round);
        }

        [Test]
        public void TurnsRotateAcrossFights()
        {
            // Player 0 of three wins the fight on the first turn: the next fight opens with player 1, not 0 again.
            Combat c = Start(3, 100, null, 1, Enemy(5, Hit(1)));
            var match = new CoopMatch(c, new[] { 0, 1, 2 }, null, null);
            Pick(c, 0, Roll500);
            match.Apply(new CoopCommand(CoopCommandKind.Bank, 0));
            Assert.AreEqual(CombatPhase.Won, c.Phase);
            Assert.AreEqual(1, match.NextFirstTurn);

            Combat d = Start(3, 100, null, 1, Enemy(500, Hit(1)));
            var next = new CoopMatch(d, new[] { 0, 1, 2 }, null, null, 2);
            Assert.AreEqual(2, next.Turn);
            Pick(d, 2, Roll100);
            CoopOutcome o = next.Apply(new CoopCommand(CoopCommandKind.Bank, 2));
            Assert.IsTrue(o.enemyRound, "the last player in the queue still ends the round");
            Assert.AreEqual(0, next.Turn);
        }

        [Test]
        public void ALeaverIsSkippedAndAJoinerGoesLast()
        {
            Combat c = Start(2, 100, null, 1, Enemy(500, Hit(4)));
            var match = new CoopMatch(c, new[] { 0, 1 }, null, null);
            // Player 0 leaves on their own turn: the turn moves on to player 1 at once.
            CoopOutcome left = match.Apply(new CoopCommand(CoopCommandKind.Leave, 0));
            Assert.IsTrue(left.applied && left.turnChanged);
            Assert.AreEqual(1, match.Turn);
            Assert.IsTrue(match.Apply(new CoopCommand(CoopCommandKind.Roll, 0)).notYourTurn || !match.Apply(new CoopCommand(CoopCommandKind.Roll, 0)).applied);
            // A new player drops in at the end of the queue, after player 1 this round.
            int joined = match.Join(Hero("h9"), 0, 0);
            Assert.AreEqual(2, joined);
            Assert.AreEqual(100, c.Party[joined].Hp, "the joiner shares the pool");
            Pick(c, 1, Roll100);
            CoopOutcome o = match.Apply(new CoopCommand(CoopCommandKind.Bank, 1));
            Assert.IsFalse(o.enemyRound);
            Assert.AreEqual(2, match.Turn);
            Pick(c, 2, Roll100);
            o = match.Apply(new CoopCommand(CoopCommandKind.Bank, 2));
            Assert.IsTrue(o.enemyRound);
            Assert.AreEqual(1, match.Turn, "the round starts with the first player still in it");
        }

        [Test]
        public void FriendshipSlamsEveryEnemyAndLeavesTheTurnAlone()
        {
            var rules = new DiceRules { friendshipSlams = 3, friendshipSlamShare = 0.2f };
            Combat c = Start(3, 100, rules, 1, Enemy(500, Hit(4)), Enemy(20, Hit(4)));
            var match = new CoopMatch(c, new[] { 0, 1, 2 }, null, null);
            int max = c.Enemies[0].MaxHp;
            CoopOutcome o = match.Apply(new CoopCommand(CoopCommandKind.Friendship, match.Turn, 0b110));
            Assert.IsTrue(o.applied);
            Assert.AreEqual(3, o.slams.Count, "one log per slam");
            Assert.AreEqual(max - 3 * (int)System.Math.Round(max * 0.2), c.Enemies[0].Hp, "three piercing slams of a fifth each");
            int max2 = c.Enemies[1].MaxHp;
            Assert.AreEqual(max2 - 3 * (int)System.Math.Round(max2 * 0.2), c.Enemies[1].Hp, "every enemy takes every slam");
            Assert.AreEqual(0, match.Turn, "the turn is untouched");
            Assert.IsFalse(o.turnChanged);
        }

        [Test]
        public void FriendshipCanWinTheFight()
        {
            var rules = new DiceRules { friendshipSlams = 3, friendshipSlamShare = 0.5f };
            Combat c = Start(2, 100, rules, 1, Enemy(40, Hit(4)));
            var match = new CoopMatch(c, new[] { 0, 1 }, null, null);
            CoopOutcome o = match.Apply(new CoopCommand(CoopCommandKind.Friendship, 0, 0b10));
            Assert.AreEqual(CombatPhase.Won, c.Phase);
            Assert.AreEqual(0, o.slams[2].Count, "slams after the win do nothing");
        }

        [Test]
        public void TheClockStaggersPausesAndComesDue()
        {
            Combat c = Start(2, 100, null, 1, Enemy(30, Hit(5)), Enemy(30, Hit(5)));
            var scaling = CoopScaling.Default();
            var clock = new EnemyClock(c, scaling, c.Coop);
            Assert.AreEqual(8f, clock.SecondsLeft(0), 0.001f);
            Assert.Greater(clock.SecondsLeft(1), clock.SecondsLeft(0), "staggered");
            clock.Paused = true;
            clock.Tick(100f);
            Assert.AreEqual(-1, clock.Due);
            clock.Paused = false;
            clock.Tick(8f);
            Assert.AreEqual(0, clock.Due);
            c.EnemyAct(0);
            clock.Restart(0);
            Assert.AreEqual(-1, clock.Due);
            Assert.AreEqual(8f, clock.SecondsLeft(0), 0.001f);
        }

        [Test]
        public void SoloStillResolvesAndRefusesBank()
        {
            var setup = new CombatSetup();
            setup.heroes.Add(Hero("band"));
            setup.enemies.Add(Enemy(30, Hit(5)));
            var c = new Combat(setup, new DiceRules(), new DiceRng(1));
            Assert.IsFalse(c.IsCoop);
            Assert.Throws<System.InvalidOperationException>(() => c.Bank(0, ActionKind.Attack));
            Assert.Throws<System.InvalidOperationException>(() => c.EnemyAct(0));
        }

        /// <summary>Plays a fight from bots and the clock, recording the command stream.</summary>
        static List<CoopCommand> PlayBots(int seed, out uint hash, out CombatPhase phase)
        {
            Combat c = Start(3, 150, new DiceRules { chargeMax = 800 }, seed, Enemy(40, Hit(6)), Enemy(40, Hit(9)));
            var moves = new List<IList<BigMove>> { new List<BigMove> { new BigMove { id = "a" } }, new List<BigMove> { new BigMove { id = "b" } }, new List<BigMove> { new BigMove { id = "c" } } };
            var match = new CoopMatch(c, new[] { 0, 1, 2 }, moves, new int[3]);
            var stream = new List<CoopCommand>();
            int seq = 0;
            for (int step = 0; step < 4000 && c.Phase == CombatPhase.Planning; step++)
            {
                // Whoever's turn it is plays; a bust passes the turn on.
                int hero = match.Turn;
                CoopCommand cmd;
                if (c.Party[hero].Hand.Phase == HandPhase.Farkled) cmd = new CoopCommand(CoopCommandKind.Pass, hero);
                else
                {
                    BotStep b = HandBot.Next(c, hero);
                    switch (b.action)
                    {
                        case BotAction.Roll: cmd = new CoopCommand(CoopCommandKind.Roll, hero); break;
                        case BotAction.Toggle: cmd = new CoopCommand(CoopCommandKind.Toggle, hero, b.die); break;
                        case BotAction.Bank: cmd = new CoopCommand(CoopCommandKind.Bank, hero); break;
                        case BotAction.Item: cmd = new CoopCommand(CoopCommandKind.Item, hero); break;
                        default: continue;
                    }
                }
                cmd.seq = ++seq;
                stream.Add(cmd);
                match.Apply(cmd);
            }
            hash = match.Hash();
            phase = c.Phase;
            return stream;
        }

        /// <summary>
        /// A bot seat never stalls its turn (playtest, Nov 13: a bot's turn came up and it never acted). Over many
        /// seeded fights with a Lucky Number, Lucky Dice and mulligans, every bot step on a turn is applied, unless the
        /// hand is a bust (the host passes it).
        /// </summary>
        [Test]
        public void BotsAlwaysFinishTheirTurn()
        {
            for (int seed = 1; seed <= 400; seed++)
            {
                var setup = new CombatSetup { coop = Row(3), poolMaxHp = 90, luckyNumber = 12 + seed % 10, freeMulligans = 1, luckyDice = 2 };
                for (int i = 0; i < 3; i++) setup.heroes.Add(Hero("h" + i));
                setup.enemies.Add(Enemy(60, Hit(7)));
                // The Baron pins dice (die_stab): up to four of the five, for a couple of turns.
                setup.enemies.Add(Enemy(45, Hit(5), new EnemyMove { id = "pin", intent = IntentKind.Attack, damage = 3, pinDice = 1 + seed % 4, pinTurns = 2 }));
                var c = new Combat(setup, new DiceRules { chargeMax = 800 }, new DiceRng(seed));
                var moves = new List<IList<BigMove>> { new List<BigMove> { new BigMove { id = "a" } }, new List<BigMove> { new BigMove { id = "b" } }, new List<BigMove> { new BigMove { id = "c" } } };
                var match = new CoopMatch(c, new[] { 0, 1, 2 }, moves, new int[3]);
                int seq = 0;
                for (int step = 0; step < 6000 && c.Phase == CombatPhase.Planning; step++)
                {
                    int hero = match.Turn;
                    TurnHand hand = c.Party[hero].Hand;
                    CoopCommand cmd;
                    if (hand.Phase == HandPhase.Farkled) cmd = new CoopCommand(CoopCommandKind.Pass, hero);
                    else
                    {
                        BotStep b = HandBot.Next(c, hero);
                        switch (b.action)
                        {
                            case BotAction.Roll: cmd = new CoopCommand(CoopCommandKind.Roll, hero); break;
                            case BotAction.Toggle: cmd = new CoopCommand(CoopCommandKind.Toggle, hero, b.die); break;
                            case BotAction.Bank: cmd = new CoopCommand(CoopCommandKind.Bank, hero); break;
                            case BotAction.Item: cmd = new CoopCommand(CoopCommandKind.Item, hero); break;
                            default:
                                Assert.Fail("seed " + seed + ": the bot waits on its own turn, hand " + hand.Phase + " faces " + string.Join(",", hand.Faces));
                                return;
                        }
                    }
                    cmd.seq = ++seq;
                    CoopOutcome o = match.Apply(cmd);
                    if (!o.applied && c.Phase == CombatPhase.Planning)
                        Assert.Fail("seed " + seed + ": " + cmd.kind + " refused on the bot's turn, hand " + hand.Phase + " faces " + string.Join(",", hand.Faces)
                            + " sel " + string.Join(",", hand.Selected) + " kept " + string.Join(",", hand.Kept) + " pinned " + hand.Pinned);
                }
                Assert.AreNotEqual(CombatPhase.Planning, c.Phase, "seed " + seed + ": the fight ends");
            }
        }

        [Test]
        public void TheSameStreamGivesTheSameFight()
        {
            uint hash;
            CombatPhase phase;
            List<CoopCommand> stream = PlayBots(7, out hash, out phase);
            Assert.AreNotEqual(CombatPhase.Planning, phase, "the bots finish the fight");

            // A second PC with the same seed applies the stream it was sent.
            Combat c = Start(3, 150, new DiceRules { chargeMax = 800 }, 7, Enemy(40, Hit(6)), Enemy(40, Hit(9)));
            var moves = new List<IList<BigMove>> { new List<BigMove> { new BigMove { id = "a" } }, new List<BigMove> { new BigMove { id = "b" } }, new List<BigMove> { new BigMove { id = "c" } } };
            var replay = new CoopMatch(c, new[] { 0, 1, 2 }, moves, new int[3]);
            foreach (CoopCommand cmd in stream) replay.Apply(cmd);
            Assert.AreEqual(hash, replay.Hash());
            Assert.AreEqual(phase, c.Phase);
        }

        // ---- Big couch parties (Andrew, Nov 14): past three players, +33% basic enemies and boss health a player ----

        [Test]
        public void RowsUpToThreeAreAsListed()
        {
            CoopScaling s = CoopScaling.Default();
            for (int p = 1; p <= 3; p++)
            {
                Assert.AreEqual(p, s.Row(p).players);
                Assert.AreEqual(1f, s.Row(p).enemyCount, 1e-4f);
                Assert.AreEqual(1f, s.Row(p).bossHp, 1e-4f);
            }
        }

        [Test]
        public void EachPlayerPastThreeAddsAThird()
        {
            CoopScaling s = CoopScaling.Default();
            CoopRow three = s.Row(3);
            CoopRow four = s.Row(4), six = s.Row(6);
            Assert.AreEqual(4, four.players);
            Assert.AreEqual(1.33f, four.enemyCount, 1e-4f);
            Assert.AreEqual(1.33f, four.bossHp, 1e-4f);
            Assert.AreEqual(1.99f, six.enemyCount, 1e-4f);
            Assert.AreEqual(1.99f, six.bossHp, 1e-4f);
            // Everything else stays at the three-player row's numbers (each enemy's health, the pool, the shares).
            Assert.AreEqual(three.enemyHp, six.enemyHp, 1e-4f);
            Assert.AreEqual(three.partyHp, six.partyHp, 1e-4f);
            Assert.AreEqual(three.ultimateNormalShare, six.ultimateNormalShare, 1e-4f);
            Assert.AreEqual(1f, three.enemyCount, 1e-4f, "growing a row never changes the listed one");
        }

        [Test]
        public void BigPartiesFightMoreEnemiesUpToTheCap()
        {
            CoopScaling s = CoopScaling.Default();
            Assert.AreEqual(3, s.EnemyCount(3, s.Row(3)));
            Assert.AreEqual(4, s.EnemyCount(3, s.Row(4)), "3 x 1.33 = 4");
            Assert.AreEqual(3, s.EnemyCount(2, s.Row(4)), "2 x 1.33 = 2.66, rounds to 3");
            Assert.AreEqual(1, s.EnemyCount(1, s.Row(4)), "1 x 1.33 rounds to 1");
            Assert.AreEqual(2, s.EnemyCount(1, s.Row(5)), "1 x 1.66 rounds to 2");
            Assert.AreEqual(6, s.EnemyCount(3, s.Row(8)), "capped at maxEnemies");
            Assert.AreEqual(2, s.EnemyCount(2, s.Row(1)), "solo and small parties fight the list as designed");
        }

        [Test]
        public void BossHealthGrowsPastThreeAndBasicEnemiesDoNot()
        {
            var boss = Enemy(100, Hit(5));
            boss.boss = true;
            var setup = new CombatSetup { coop = CoopScaling.Default().Row(5), poolMaxHp = 200 };
            for (int i = 0; i < 5; i++) setup.heroes.Add(Hero("h" + i));
            setup.enemies.Add(boss);
            setup.enemies.Add(Enemy(30, Hit(5)));
            var c = new Combat(setup, new DiceRules(), new DiceRng(1));
            Assert.AreEqual(Mathf(100 * 3f * 1.66f), c.Enemies[0].MaxHp, "the three-player 3x, then +66%");
            Assert.AreEqual(90, c.Enemies[1].MaxHp, "a basic enemy keeps the three-player 3x");
        }

        static int Mathf(float v) { return (int)System.Math.Round(v, System.MidpointRounding.AwayFromZero); }

        [Test]
        public void SixHeroesTakeTurnsThenTheEnemiesAct()
        {
            Combat c = Start(6, 200, null, 3, Enemy(5000, Hit(4)));
            var moves = new List<IList<BigMove>>();
            for (int i = 0; i < 6; i++) moves.Add(new List<BigMove> { new BigMove { id = "m" + i } });
            // Two knights, two mages, two archers: six band slots, each its own hero.
            var match = new CoopMatch(c, new[] { 0, 1, 2, 3, 4, 5 }, moves, new int[6]);
            for (int h = 0; h < 6; h++)
            {
                Assert.AreEqual(h, match.Turn);
                Pick(c, h, Roll100);
                CoopOutcome o = match.Apply(new CoopCommand(CoopCommandKind.Bank, h));
                Assert.IsTrue(o.applied, "hero " + h + " banks on their turn");
                Assert.AreEqual(h == 5, o.enemyRound, "the enemies act only after the sixth turn");
            }
            Assert.AreEqual(0, match.Turn, "a new round starts with the first hero");
            Assert.AreEqual(196, c.PartyHp);
        }
    }
}
