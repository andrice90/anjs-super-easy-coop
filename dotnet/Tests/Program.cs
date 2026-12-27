using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Threading;
using DiceParty;
using EasyCoop;

static class Program
{
    static int checks;

    static int Main(string[] args)
    {
        CoopLog.Warn = CoopLog.Error = m => { if (args.Contains("-v")) Console.WriteLine("    " + m); };
        int failed = 0;
        foreach (var t in typeof(Tests).GetMethods(BindingFlags.Static | BindingFlags.Public).Where(m => m.GetParameters().Length == 0))
        {
            var clock = Stopwatch.StartNew();
            try { t.Invoke(null, null); Console.WriteLine($"ok    {t.Name} ({clock.ElapsedMilliseconds} ms)"); }
            catch (TargetInvocationException e)
            {
                failed++;
                Console.WriteLine($"FAIL  {t.Name}: {e.InnerException}");
            }
        }
        Console.WriteLine(failed == 0 ? $"All good: {checks} checks" : $"{failed} tests failed");
        return failed == 0 ? 0 : 1;
    }

    public static void Check(bool ok, string what) { checks++; if (!ok) throw new Exception(what); }
    public static void Same<T>(T want, T got, string what) => Check(EqualityComparer<T>.Default.Equals(want, got), $"{what}: wanted {want}, got {got}");
}

/// <summary>A few PCs on a fake network, ticked together at 60 frames a second.</summary>
sealed class Room
{
    public readonly FakeNet Net = new FakeNet();
    public readonly List<CoopSession> All = new List<CoopSession>();
    public CoopSession Host => All[0];

    public static CoopConfig Config(string extra = "") => CoopConfig.Parse(
        "{\"gameId\":\"test\",\"maxPlayers\":4,\"scaling\":{\"enemyHealth\":0.5},\"emotes\":[\"HI\"]" + (extra == "" ? "" : "," + extra) + "}");

    public Room(string extra = "")
    {
        var s = new CoopSession(Config(extra));
        Program.Check(s.HostOnline(Net.Host(), out _), "host opens");
        All.Add(s);
    }

    public CoopSession Add(string extra = "", string token = null)
    {
        var s = new CoopSession(Config(extra), token);
        All.Add(s);
        Run(0.01); // its clock starts
        s.JoinOnline(Net.Join(), out _);
        return s;
    }

    public void Run(double seconds, Action each = null)
    {
        for (double t = 0; t < seconds; t += 1 / 60.0)
        {
            Net.Now += 1 / 60.0;
            // Every PC's own clock reads something else.
            for (int i = 0; i < All.Count; i++) All[i].Tick(Net.Now + i * 100);
            each?.Invoke();
        }
    }

    public void SitAndReady()
    {
        foreach (var s in All) s.Join(SeatSource.Keyboard, "keyboard", "P" + All.IndexOf(s));
        Run(0.3);
        foreach (var s in All) s.SetReady(s.LocalSeat("keyboard"), true);
        Run(0.3);
    }
}

static class Tests
{
    static void Check(bool ok, string what) => Program.Check(ok, what);
    static void Same<T>(T want, T got, string what) => Program.Same(want, got, what);
    const string Turns = "\"sync\":\"turns\"";

    public static void Json_reads_and_writes()
    {
        var j = Json.Parse(" {\"a\":[1,-2.5e1,\"x\\n\\u0041\\\"\"],\"b\":{\"c\":true,\"d\":null}} ");
        Same(-25.0, j.Get("a").Items[1].Num(), "number");
        Same("x\nA\"", j.Get("a").Items[2].Str(), "string");
        Check(j.Get("b").Get("c").Bool() && j.Get("no").Get("way").IsNull, "missing keys are null");
        Same(j.ToString(), Json.Parse(j.ToString()).ToString(), "round trip");
        foreach (string bad in new[] { "", "{", "[1,]", "{\"a\"}", "\"x", "1 2", "nul", "{a:1}", new string('[', 500), "\"\\q\"" })
            Check(!Json.TryParse(bad, out _), "refuses " + (bad.Length > 20 ? "deep nesting" : bad));
    }

    public static void Config_checks_its_values()
    {
        var c = CoopConfig.Parse("{\"modes\":{\"phones\":true},\"phone\":{\"layout\":\"pad\",\"buttons\":[{\"id\":\"A\",\"label\":\"JUMP\"}]},\"scaling\":{\"x\":0.5}}");
        Check(c.Phones && !c.Steam && c.PhoneButtons[0].Label == "JUMP", "reads");
        Same(2.0, c.Scale("x", 3), "scale"); Same(1.0, c.Scale("x", 1), "solo is never scaled"); Same(1.0, c.Scale("y", 4), "unknown is 1");
        foreach (string bad in new[] { "{\"sync\":\"magic\"}", "{\"phone\":{\"buttons\":[{\"id\":\"Z\"}]}}" })
        {
            bool threw = false;
            try { CoopConfig.Parse(bad); } catch (FormatException) { threw = true; }
            Check(threw, "refuses " + bad);
        }
    }

    public static void A_quick_tap_is_never_lost_or_doubled()
    {
        var s = new CoopSession(Room.Config());
        var seat = s.Join(SeatSource.Pad, "pad:1");
        var down = new CoopInput(); down.Set(CoopButton.A, true);
        seat.Controls.Feed(down); seat.Controls.Feed(default); // pressed and let go between two frames
        s.Tick(1);
        Check(seat.Input.WasPressed(CoopButton.A) && !seat.Input.IsHeld(CoopButton.A), "seen");
        Check(seat.Controls.TakePress(CoopButton.A), "a physics step sees it");
        Check(!seat.Controls.TakePress(CoopButton.A), "once");
        seat.Controls.Feed(default); s.Tick(1.016);
        Check(!seat.Input.WasPressed(CoopButton.A), "for one frame");
        seat.Controls.Feed(new CoopInput { LookX = 3 }); seat.Controls.Feed(new CoopInput { LookX = 4 }); s.Tick(1.03);
        Same(7f, seat.Input.LookX, "look adds up");
        seat.Controls.Feed(new CoopInput { MoveX = 1, MoveY = 1 }); s.Tick(1.05);
        Check(Math.Abs(seat.Input.MoveX - 0.7071f) < 0.001f, "a diagonal is no faster");
        s.Tick(3);
        Same(0f, seat.Input.MoveX, "a silent device lets go");
        seat.Controls.Feed(new CoopInput { MoveX = float.NaN }); s.Tick(3.1);
        Same(0f, seat.Input.MoveX, "not a number is nothing");
    }

    public static void Lobby_rules()
    {
        var s = new CoopSession(Room.Config("\"characters\":[\"KNIGHT\",\"MAGE\",\"ARCHER\",\"BARD\"],\"repeatCharacters\":false"));
        s.Tick(0);
        Same("NOBODY'S IN YET", s.StartBlocker, "empty");
        var a = s.Join(SeatSource.Keyboard, "keyboard", "  Anna\u0007 <b>  ");
        Same("Anna b", a.Name, "name is cleaned");
        var b = s.Join(SeatSource.Pad, "pad:1");
        Check(a.Captain && !b.Captain, "first in is captain");
        Check(a.Color != b.Color && a.Character != b.Character, "different colours and characters");
        Check(s.Join(SeatSource.Pad, "pad:1") == b, "the same device is the same seat");
        s.SetCharacter(b, a.Character); Check(b.Character != a.Character, "taken character refused");
        s.SetColor(b, b.Color - 1); Check(b.Color != a.Color, "taken colour skipped");
        s.AddBot(); s.AddBot(); Check(s.IsFull && s.AddBot() == null, "full");
        var c = s.Join(SeatSource.Pad, "pad:2");
        Check(c != null && s.Seats.Count == 4, "a person takes a bot's place");
        Check(!s.StartGame(), "not until everyone's ready");
        s.SetReady(a, true); s.SetReady(b, true); s.SetReady(c, true);
        Check(s.StartGame() && a.Playing && s.StartSeats.Length == 4, "starts");
        s.Leave(a);
        Check(b.Captain, "captain passes on");
        s.EndGame("DONE"); s.ReturnToLobby();
        Check(!b.Ready && s.Phase == CoopPhase.Lobby, "back in the lobby");
    }

    public static void Online_seats_belong_to_their_own_PC()
    {
        var r = new Room(); var c1 = r.Add(); var c2 = r.Add();
        r.Run(0.3);
        Check(c1.Joined && c2.Joined && c1.LocalPeer != c2.LocalPeer, "both in");
        r.SitAndReady();
        Same(3, c1.Seats.Count, "everyone sees everyone");
        var theirs = c1.Seats.Find(c2.LocalSeat("keyboard").Id);
        c1.SetName(theirs, "HACKED"); c1.Leave(theirs); r.Run(0.3);
        Same("P2", r.Host.Seats.Find(theirs.Id).Name, "can't touch another PC's seat");
        Check(theirs.DeviceKey == "", "device keys aren't shared");
        c1.Join(SeatSource.Pad, "pad:9"); r.Run(0.3);
        Check(c1.LocalSeat("pad:9") != null && c1.LocalSeat("pad:9").Peer == c1.LocalPeer, "a second player on a client PC");
        string refused = null; c2.Refused += w => refused = w;
        c2.Join(SeatSource.Pad, "pad:1"); r.Run(0.3);
        Same("THE GAME IS FULL", refused, "fifth player");
        var late = r.Add(); string why = null; late.Disconnected += w => why = w; r.Run(0.5);
        Same("THE GAME IS FULL", why, "a full game turns a PC away");
    }

    public static void Mismatched_builds_refuse_each_other()
    {
        var r = new Room();
        foreach (string extra in new[] { "\"protocol\":2", "\"gameId\":\"other\"" })
        {
            var c = r.Add(extra); string why = null; c.Disconnected += w => why = w; r.Run(0.5);
            Check(why != null && why.Contains("DIFFERENT"), "refused: " + why);
            Check(c.IsHost && !c.IsOnline, "and is a plain local session again");
        }
        Same(0, r.Host.PeerCount, "nobody got in");
    }

    public static void Host_reads_a_clients_controls()
    {
        var r = new Room(); var c = r.Add(); r.Net.Loss = 0.3; r.Run(0.5); r.SitAndReady();
        var mine = c.LocalSeat("keyboard"); var seat = r.Host.Seats.Find(mine.Id);
        int presses = 0; bool down = false; int frame = 0; float look = 0;
        r.Run(5, () =>
        {
            frame++; down = frame % 20 == 0;
            var i = new CoopInput { MoveX = 0.5f, LookX = 1 }; i.Set(CoopButton.A, down);
            mine.Controls.Feed(i);
            if (seat.Input.WasPressed(CoopButton.A)) presses++;
            look += seat.Input.LookX;
        });
        Check(presses >= 14 && presses <= 15, "every press arrives with 30% loss, got " + presses);
        Check(Math.Abs(seat.Input.MoveX - 0.5f) < 0.02f, "stick");
    }

    static DiceRules[] StartDice(Room r)
    {
        var rules = r.All.Select(s => new DiceRules(s)).ToArray();
        r.Run(0.3); r.SitAndReady();
        Check(r.Host.StartGame(), "starts: " + r.Host.StartBlocker);
        r.Run(0.2);
        return rules;
    }

    /// <summary>Whoever's turn it is presses a choice on their own PC.</summary>
    static void PlaySome(Room r, DiceRules[] rules, int moves, Random random)
    {
        for (int m = 0; m < moves && r.Host.Phase == CoopPhase.Playing; m++)
        {
            foreach (var s in r.All)
                foreach (var seat in s.Seats.All)
                {
                    if (!s.IsLocal(seat) || !seat.View.YourTurn || !seat.IsHuman) continue;
                    var open = seat.View.Choices.Where(c => !c.Disabled).ToList();
                    if (open.Count > 0) { var c = open[random.Next(open.Count)]; s.Submit(seat, c.Kind, c.A, c.B); }
                }
            r.Run(0.12);
        }
    }

    static void SameState(Room r, DiceRules[] rules, string when)
    {
        for (int i = 1; i < rules.Length; i++)
            Same(r.Host.Commands.StateHash(), r.All[i].Commands.StateHash(), when + ": PC " + i + " agrees with the host");
    }

    public static void Turn_based_PCs_stay_together()
    {
        var r = new Room(Turns); r.Net.Loss = 0.2; r.Add(Turns); r.Add(Turns);
        var rules = StartDice(r);
        Same(120, rules[1].GiantMax, "scaled for three");
        int drift = 0; foreach (var s in r.All) s.DriftFound += _ => drift++;
        PlaySome(r, rules, 60, new Random(3)); r.Run(0.3);
        Check(r.Host.Commands.LastSeq > 30, "moves were made: " + r.Host.Commands.LastSeq);
        SameState(r, rules, "after a while"); Same(0, drift, "no drift");
    }

    public static void Moves_are_checked_by_the_host()
    {
        var r = new Room(Turns); var c = r.Add(Turns); var rules = StartDice(r);
        var client = c.LocalSeat("keyboard"); var hosts = r.Host.LocalSeat("keyboard");
        int before = r.Host.Commands.LastSeq;
        c.Submit(client, "roll"); // the host is first
        c.Submit(client, "$leave"); c.Submit(client, "cheat", 99); c.Submit(c.Seats.Find(hosts.Id), "roll");
        r.Run(0.3);
        Same(before, r.Host.Commands.LastSeq, "out of turn, made up, and someone else's: all refused");
        r.Host.Submit(hosts, "roll"); r.Host.Submit(hosts, "keep", 0); r.Host.Submit(hosts, "keep", 7); r.Run(0.3);
        Same(before + 2, r.Host.Commands.LastSeq, "real ones count, two in one tick too");
        r.Host.SetPaused(true); r.Run(0.2);
        Check(c.Paused, "clients pause"); r.Host.Submit(hosts, "roll"); c.Submit(client, "roll"); r.Run(0.2);
        Same(before + 2, r.Host.Commands.LastSeq, "nothing moves while paused");
    }

    public static void Late_joiner_and_leaver_in_a_turn_based_game()
    {
        Room r; List<DiceRules> rules;
        do // the dice differ each time, and a lucky party has already won by now
        {
            r = new Room(Turns); r.Add(Turns); rules = StartDice(r).ToList();
            PlaySome(r, rules.ToArray(), 12, new Random(5));
        } while (r.Host.Phase != CoopPhase.Playing);
        var c = r.Add(Turns); rules.Add(new DiceRules(c)); bool replayed = false; c.Commands.Apply += _ => replayed |= c.Commands.Replaying;
        r.Run(0.4);
        Check(replayed, "the log is replayed"); SameState(r, rules.ToArray(), "watching");
        c.Join(SeatSource.Keyboard, "keyboard", "LATE"); r.Run(0.3);
        c.SetReady(c.LocalSeat("keyboard"), true); r.Run(0.3);
        Same(3, rules[0].Party.Count, "in the party"); SameState(r, rules.ToArray(), "joined");
        PlaySome(r, rules.ToArray(), 10, new Random(6)); r.Run(0.3); SameState(r, rules.ToArray(), "playing on");
        if (r.Host.Phase != CoopPhase.Playing) return;
        r.All[1].Leave(r.All[1].LocalSeat("keyboard")); r.Run(0.3);
        Same(2, rules[2].Party.Count, "left"); SameState(r, rules.ToArray(), "after leaving");
    }

    public static void A_PC_that_drifts_is_put_right()
    {
        var r = new Room(Turns); var c = r.Add(Turns); var rules = StartDice(r);
        int found = 0; c.DriftFound += _ => found++;
        r.Run(6);
        rules[1].GiantHealth += 5; // a bug
        PlaySome(r, rules, 4, new Random(9)); r.Run(0.5);
        Check(found >= 1, "noticed"); SameState(r, rules, "after the replay");
    }

    public static void Dropped_player_waits_then_a_bot_plays_then_they_return()
    {
        var r = new Room(Turns + ",\"awaySeconds\":2"); var c = r.Add(Turns, "token-of-the-client"); var rules = StartDice(r);
        int id = c.LocalSeat("keyboard").Id; var seat = r.Host.Seats.Find(id);
        c.LeaveOnline(); r.All.Remove(c); r.Run(0.5);
        Check(!seat.Here && seat.Playing && !seat.BotTookOver, "the seat waits");
        r.Host.Submit(r.Host.LocalSeat("keyboard"), "roll"); r.Host.Submit(r.Host.LocalSeat("keyboard"), "hit");
        int at = r.Host.Commands.Moves.Count; r.Run(6);
        Check(seat.BotTookOver && r.Host.Commands.LastSeq > at, "a bot takes their turn");
        var back = r.Add(Turns, "token-of-the-client"); var rules2 = new DiceRules(back); r.Run(0.3);
        back.Join(SeatSource.Keyboard, "keyboard", "X"); r.Run(0.3);
        Check(back.LocalSeat("keyboard") != null && back.LocalSeat("keyboard").Id == id, "the same seat back");
        Check(seat.Here && !seat.BotTookOver, "and their own hands on it");
        Same(rules[0].GiantHealth, rules2.GiantHealth, "caught up");
    }

    public static void Two_copies_with_one_token_are_two_players()
    {
        var r = new Room(); var a = r.Add("", "same"); var b = r.Add("", "same"); r.Run(0.3); r.SitAndReady();
        Check(a.LocalSeat("keyboard").Id != b.LocalSeat("keyboard").Id && r.Host.Seats.Count == 3, "not mixed up");
    }

    public static void Whole_dice_games_with_bots_finish()
    {
        for (int n = 1; n <= 4; n++)
        {
            var s = new CoopSession(Room.Config(Turns)); var rules = new DiceRules(s);
            double t = 0; s.Tick(t);
            for (int i = 0; i < n; i++) s.AddBot();
            Check(s.StartGame(), "bots start");
            while (s.Phase == CoopPhase.Playing && t < 3000) s.Tick(t += 0.1);
            Same(CoopPhase.Ended, s.Phase, n + " bots finish a game"); Check(s.Result.Length > 0, "with a result");
        }
    }

    public static void Things_move_on_every_PC()
    {
        var r = new Room(); r.Net.Loss = 0.1; var c1 = r.Add(); var c2 = r.Add(); r.Run(0.3); r.SitAndReady();
        r.Host.PlayerIn += s => r.Host.World.Spawn("player", new CoopPose(s.Id, 0, 0), s.Id);
        r.Host.StartGame(); r.Run(0.3);
        foreach (var s in r.All) Same(3, s.World.Count, "three players everywhere");
        var enemy = r.Host.World.Spawn("enemy", new CoopPose(0, 0, 5)); r.Host.World.Set(enemy, "hp", 10); r.Run(0.2);
        Same(10.0, c1.World.Find(enemy.Id).Num("hp"), "values");
        var mine = c1.World.Of(c1.LocalSeat("keyboard").Id, "player"); Check(mine.Mine, "a client moves its own player");
        double x = 0, worst = 0, last = double.NaN; int id = mine.Id;
        r.Run(3, () =>
        {
            x += 5 / 60.0; mine.Move(new CoopPose((float)x, 0, 0), 5f);
            enemy.Move(new CoopPose(0, 0, 5 - (float)x));
            double seen = c2.World.Find(id).Smoothed(c2.HostTime).X;
            if (x > 5) { if (!double.IsNaN(last)) worst = Math.Max(worst, Math.Abs(seen - last)); last = seen; }
        });
        Check(worst < 0.25, "and it's smooth on the third PC: worst step " + worst.ToString("0.000"));
        Check(x - last < 2.0, "and close behind: " + (x - last).ToString("0.00") + " units at 5 a second");
        Same(5f, c2.World.Find(id).Extras[0], "extras travel");
        string log = ""; enemy.Asked += (w, v, from) => log += w + v + "@" + (from == c1.LocalPeer);
        foreach (var s in r.All) s.World.Find(id).Heard += (w, v) => log += w;
        c1.World.Find(enemy.Id).Ask("hit", 5); mine.Shout("jump"); c1.World.Find(enemy.Id).Shout("no"); c2.World.Find(id).Shout("no"); r.Run(0.2);
        Same("jumphit5@Truejumpjump", log, "asks reach the host, shouts reach everyone, others' things can't be shouted");
        c1.World.Find(enemy.Id).Move(new CoopPose(99, 0, 0)); r.Run(0.2);
        Check(enemy.Pose.X < 1, "a client can't move the host's things");
        r.Host.World.Teleport(r.Host.World.Find(id), new CoopPose(50, 0, 0)); r.Run(0.2);
        Same(50f, c1.World.Find(id).Pose.X, "the host can put a player somewhere");
        var late = r.Add(); r.Run(0.5);
        Same(4, late.World.Count, "a late PC gets the world"); Same(10.0, late.World.Find(enemy.Id).Num("hp"), "and its values");
        Check(late.World.Find(id).Pose.X > 40, "where it is now, not where it started");
        c1.LeaveOnline(); r.All.Remove(c1); r.Run(0.3);
        Check(r.Host.World.Find(id).Mine, "a dropped player's body goes to the host");
        r.Host.Leave(r.Host.Seats.Find(mine.Seat)); r.Run(0.3);
        Check(c2.World.Find(id) == null, "and is gone when they are");
        bool threw = false; try { c2.World.Spawn("enemy", default); } catch (InvalidOperationException) { threw = true; }
        Check(threw, "only the host spawns");
    }

    public static void Messages_votes_emotes_and_gates()
    {
        var r = new Room(); var c = r.Add(); r.Run(0.3); r.SitAndReady();
        int hitBy = -1, boom = 0; string emote = "";
        r.Host.On("hit", (from, m) => { hitBy = from; Same(12, m.I32(), "body"); });
        foreach (var s in r.All) s.On("boom", (from, m) => boom++);
        foreach (var s in r.All) s.Emoted += (seat, e) => emote += seat.Name + e;
        c.Tell("hit", new WireWriter().I32(12)); r.Host.Announce("boom"); c.Emote(c.LocalSeat("keyboard"), 0); r.Run(0.3);
        Check(hitBy == c.LocalPeer && boom == 2, "told and announced"); Same("P1" + "0" + "P10", emote, "emote on both");
        int winner = -1; r.Host.OpenVote("MAP?", new[] { "A", "B" }, 10, w => winner = w); r.Run(0.2);
        Same("B", c.Vote.Options[1], "the client sees it");
        c.CastVote(c.LocalSeat("keyboard"), 1); r.Run(0.2); Same(1, r.Host.Vote.VotesFor(1), "counted"); Same(-1, winner, "waits");
        r.Host.CastVote(r.Host.LocalSeat("keyboard"), 1); r.Run(0.2); Same(1, winner, "done once all are in"); Check(c.Vote == null, "closed");
        r.Host.OpenVote("?", new[] { "A", "B", "C" }, 1, w => winner = w); r.Run(1.3); Check(winner >= 0 && winner < 3, "time's up: chance decides");
        Check(!r.Host.EveryoneArrived("wave 1"), "gate shut"); c.Arrive("wave 1"); r.Run(0.2); Check(r.Host.EveryoneArrived("wave 1"), "gate open");
    }

    public static void Garbage_never_hurts_the_host()
    {
        var r = new Room(); var c = r.Add(); r.Run(0.3); r.SitAndReady(); r.Host.StartGame(); r.Run(0.2);
        var random = new Random(1);
        for (int round = 0; round < 400; round++)
        {
            var bad = r.Net.Join(); bad.Start(); r.Run(0.05);
            if (round % 2 == 0)
            {
                var hello = new WireWriter().U8(1).U32(0x434F4F50).U16(1).Str("test").U16(1).Str("evil" + round);
                bad.Send(0, hello.Buffer, hello.Length, true);
            }
            for (int i = 0; i < 6; i++)
            {
                var data = new byte[random.Next(0, 60)]; random.NextBytes(data);
                if (data.Length > 0) data[0] = (byte)random.Next(0, 26);
                bad.Send(0, data, data.Length, true);
            }
            r.Run(0.05);
            bad.Dispose();
        }
        r.Run(0.3);
        Check(r.Host.Phase == CoopPhase.Playing && c.Joined && c.LocalSeat("keyboard") != null, "the game goes on");
        Same(1, r.Host.PeerCount, "and the rest are gone");
    }

    public static void Party_rules()
    {
        var log = new List<string>();
        PartyRules New(string mode, int n)
        {
            log.Clear(); var p = new PartyRules(mode); for (int i = 1; i <= n; i++) p.Add(i, 10);
            p.WentDown += s => log.Add("down" + s); p.GotUp += s => log.Add("up" + s); p.WentOut += s => log.Add("out" + s); p.PartyWiped += () => log.Add("wiped");
            return p;
        }
        var a = New("revive", 2); a.Damage(1, 50); Check(!a.CanAct(1), "down");
        for (int i = 0; i < 31; i++) { a.Help(1, 2); a.Tick(0.1); } Check(a.CanAct(1) && a.HealthOf(1) == 5, "revived at half");
        a.Damage(1, 5); a.Damage(2, 10); Same("down1,up1,down1,down2,wiped", string.Join(",", log), "all down is lost");
        a = New("revive", 2); a.Damage(1, 10); for (int i = 0; i < 305; i++) a.Tick(0.1); Same("down1,out1", string.Join(",", log), "bleeds out");
        a = New("revive", 1); a.Damage(1, 10); Same("out1,wiped", string.Join(",", log), "alone there's nobody to help");
        a = New("respawn", 2); a.Damage(1, 10); a.Damage(2, 10); for (int i = 0; i < 51; i++) a.Tick(0.1); Same("down1,down2,up1,up2", string.Join(",", log), "respawn");
        a = New("shared", 3); a.Damage(1, 12); Same(18.0, a.HealthOf(3), "one pool"); a.Remove(1); Check(Math.Abs(a.HealthOf(3) - 12) < 0.01, "leaver takes a share"); a.Damage(2, 12); Same("wiped", string.Join(",", log), "pool empty");
        a = New("out", 2); a.Damage(1, 10); a.Damage(2, 10); Same("out1,out2,wiped", string.Join(",", log), "out"); a.Restore(); Check(a.CanAct(1), "next round");
        a.Damage(1, double.NaN); a.Damage(1, -5); Same(10.0, a.HealthOf(1), "nonsense damage does nothing");
    }

    // ---------- Real sockets ----------

    static void Until(Func<bool> done, double seconds, string what, params CoopSession[] tick)
    {
        var clock = Stopwatch.StartNew();
        while (!done())
        {
            Check(clock.Elapsed.TotalSeconds < seconds, "in time: " + what);
            foreach (var s in tick) s.Tick(Time);
            Thread.Sleep(5);
        }
        Check(true, what);
    }

    static readonly Stopwatch time = Stopwatch.StartNew();
    static double Time => time.Elapsed.TotalSeconds;

    public static void A_real_LAN_game()
    {
        var h = new CoopSession(Room.Config(Turns)); var c = new CoopSession(Room.Config(Turns)); h.Tick(Time); c.Tick(Time);
        var t = TcpTransport.Host(0, IPAddress.Loopback); Check(h.HostOnline(t, out string error), "opens " + error);
        var hr = new DiceRules(h); var cr = new DiceRules(c);
        Check(c.JoinOnline(TcpTransport.Join("127.0.0.1:" + t.Port), out _), "dials");
        Until(() => c.Joined && c.Seats.Count >= 0, 5, "joined", h, c);
        h.Join(SeatSource.Keyboard, "keyboard", "HOST"); c.Join(SeatSource.Keyboard, "keyboard", "GUEST");
        Until(() => c.Seats.Count == 2 && c.LocalSeat("keyboard") != null, 5, "seated", h, c);
        h.SetReady(h.LocalSeat("keyboard"), true); c.SetReady(c.LocalSeat("keyboard"), true);
        Until(() => h.StartBlocker == "", 5, "ready", h, c); h.StartGame();
        Until(() => c.Phase == CoopPhase.Playing, 5, "started", h, c);
        h.Submit(h.LocalSeat("keyboard"), "roll"); h.Submit(h.LocalSeat("keyboard"), "hit");
        Until(() => c.LocalSeat("keyboard").View.YourTurn, 5, "client's turn", h, c);
        c.Submit(c.LocalSeat("keyboard"), "roll");
        Until(() => hr.Party[1].Faces[0] > 0 && cr.Party[1].Faces.SequenceEqual(hr.Party[1].Faces), 5, "same dice", h, c);
        string why = null; c.Disconnected += w => why = w; h.LeaveOnline();
        Until(() => why != null, 5, "goodbye", h, c); Same("THE HOST CLOSED THE GAME", why, "with a reason");
        c.JoinOnline(TcpTransport.Join("127.0.0.1:" + t.Port), out _); why = null;
        Until(() => why != null, 8, "nobody there", c); Check(why.StartsWith("COULDN'T CONNECT"), why);
    }

    public static void LAN_games_are_found()
    {
        var config = Room.Config();
        using (LanDiscovery.Announce(config, 4242, () => new LanDiscovery.Game { HostName = "ANNA", Players = 2, MaxPlayers = 4 }))
        using (var listen = LanDiscovery.Listen(config))
        using (var other = LanDiscovery.Listen(CoopConfig.Parse("{\"gameId\":\"something-else\"}")))
        {
            Until(() => listen.Games().Count > 0, 5, "heard");
            var g = listen.Games()[0]; Check(g.HostName == "ANNA" && g.Address.EndsWith(":4242") && g.Players == 2, "details");
            Same(0, other.Games().Count, "another game doesn't list it");
        }
    }

    static string Page()
    {
        string dir = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(dir, "phone"))) dir = Path.GetDirectoryName(dir) ?? throw new Exception("no phone folder");
        return Path.Combine(dir, "phone");
    }

    static string Http(int port, string path)
    {
        using (var c = new TcpClient("127.0.0.1", port))
        {
            var s = c.GetStream(); var b = Encoding.ASCII.GetBytes("GET " + path + " HTTP/1.1\r\nHost: x\r\n\r\n"); s.Write(b, 0, b.Length);
            return new StreamReader(s).ReadToEnd();
        }
    }

    sealed class FakePhone : IDisposable
    {
        public readonly ClientWebSocket Socket = new ClientWebSocket();
        public readonly List<Json> Heard = new List<Json>();
        public FakePhone(int port, string origin = null)
        {
            Socket.Options.SetRequestHeader("Origin", origin ?? "http://127.0.0.1:" + port);
            Socket.ConnectAsync(new Uri("ws://127.0.0.1:" + port + "/ws"), CancellationToken.None).Wait(3000);
            new Thread(() =>
            {
                var buffer = new byte[65536];
                try
                {
                    while (Socket.State == WebSocketState.Open)
                    {
                        var r = Socket.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None).Result;
                        if (r.MessageType == WebSocketMessageType.Text) lock (Heard) Heard.Add(Json.Parse(Encoding.UTF8.GetString(buffer, 0, r.Count)));
                    }
                }
                catch (AggregateException) { }
            }) { IsBackground = true }.Start();
        }
        public void Say(string json) => Socket.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(json)), WebSocketMessageType.Text, true, CancellationToken.None).Wait();
        public void Bytes(params byte[] b) => Socket.SendAsync(new ArraySegment<byte>(b), WebSocketMessageType.Binary, true, CancellationToken.None).Wait();
        public Json Last(string t) { lock (Heard) return Heard.LastOrDefault(j => j.Get("t").Str() == t) ?? Json.Null; }
        public void Dispose() => Socket.Abort();
    }

    public static void Phones_on_real_sockets()
    {
        var s = new CoopSession(Room.Config()); s.Tick(Time);
        Check(s.OpenCouch(Page(), IPAddress.Loopback), "opens");
        int port = s.Couch.Port;
        Check(Http(port, "/").Contains("200 OK") && Http(port, "/").Contains("<script"), "serves the page");
        foreach (string path in new[] { "/../README.md", "/%2e%2e/README.md", "//etc/passwd", "/nothing", "/C:/x" }) Check(Http(port, path).Contains("404"), "refuses " + path);
        bool blocked = false; try { using (var evil = new FakePhone(port, "http://evil.example")) blocked = evil.Socket.State != WebSocketState.Open; } catch (AggregateException) { blocked = true; }
        Check(blocked, "refuses a page from somewhere else");

        const string token = "0123456789abcdef-one";
        var p = new FakePhone(port); p.Say("{\"t\":\"hello\",\"token\":\"" + token + "\"}");
        Until(() => p.Last("hello").Get("title").Str() != "", 3, "hello", s);
        p.Say("{\"t\":\"join\",\"name\":\"Anna\"}"); Until(() => s.Seats.Count == 1 && p.Last("state").Get("captain").Bool(), 3, "joined as captain", s);
        var seat = s.Seats.All[0]; Same("Anna", seat.Name, "name"); Same(SeatSource.Phone, seat.Source, "source");
        p.Say("not json"); p.Say("{\"t\":\"cap\",\"cmd\":\"addBot\"}"); p.Say("{\"t\":\"ready\",\"on\":true}"); p.Say("{\"t\":\"cap\",\"cmd\":\"start\"}");
        Until(() => s.Phase == CoopPhase.Playing, 3, "captain starts it", s);
        p.Bytes(1, 0, 0, 127, 0, 0, 0, 16, 0, 0, 0, 1, 0, 1, 0); // stick right, 2 px of touchpad, A down
        bool pressed = false; float look = 0; Until(() => { pressed |= seat.Input.WasPressed(CoopButton.A); look += seat.Input.LookX; return seat.Input.MoveX > 0.99f; }, 3, "stick", s);
        Check(pressed && Math.Abs(look - 2) < 0.01, "button and touchpad");
        var second = new FakePhone(port); second.Say("{\"t\":\"cap\",\"cmd\":\"lobby\"}"); second.Say("{\"t\":\"hello\",\"token\":\"short\"}"); second.Say("{\"t\":\"join\",\"name\":\"X\"}"); Thread.Sleep(100); s.Tick(Time);
        Check(s.Phase == CoopPhase.Playing && s.Seats.Count == 2, "a stranger can't do anything without a proper token");
        p.Dispose(); Until(() => !seat.Here, 3, "drop noticed", s);
        var back = new FakePhone(port); back.Say("{\"t\":\"hello\",\"token\":\"" + token + "\"}");
        Until(() => seat.Here && back.Last("state").Get("you").Int() == seat.Id, 3, "the same seat after a reload", s);
        s.Couch.Buzz(seat, 30); Until(() => back.Last("buzz").Get("p").Items.Count == 1, 3, "buzz", s);
        s.CloseCouch(); Until(() => back.Last("closed").Get("again").Bool(), 3, "told it's over");
        back.Dispose(); second.Dispose();
    }

    public static void Qr_code_shape()
    {
        var q = EasyCoop.Couch.QrCode.WithQuietZone("http://192.168.1.23:8080");
        Same(33, q.GetLength(0), "version 2 plus the quiet zone"); Check(q[4, 4] && q[7, 7] && !q[5, 5] && !q[0, 0], "finder square");
        Check(EasyCoop.Couch.QrCode.Encode(new string('x', 200)) == null, "too long is null");
    }
}
