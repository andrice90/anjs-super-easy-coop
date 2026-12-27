using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using EasyCoop;
using OrbRushSample;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.SceneManagement;
using Pointer = UnityEngine.InputSystem.Pointer;

static class SimProgram
{
    static int checks;

    static int Main(string[] args)
    {
        int failed = 0;
        foreach (var t in typeof(SimTests).GetMethods(BindingFlags.Static | BindingFlags.Public))
        {
            if (args.Length > 0 && !t.Name.Contains(args[0])) continue;
            try { t.Invoke(null, null); Check(Debug.Errors.Count == 0, "errors were logged"); Console.WriteLine("ok    " + t.Name); }
            catch (TargetInvocationException e) { failed++; Console.WriteLine($"FAIL  {t.Name}: {e.InnerException}"); }
            catch (Exception e) { failed++; Console.WriteLine($"FAIL  {t.Name}: {e.Message}"); }
            Engine.Quit();
        }
        Console.WriteLine(failed == 0 ? $"All good: {checks} checks" : $"{failed} tests failed");
        return failed == 0 ? 0 : 1;
    }

    public static void Check(bool ok, string what) { checks++; if (!ok) throw new Exception(what); }
    public static void Same<T>(T want, T got, string what) => Check(EqualityComparer<T>.Default.Equals(want, got), $"{what}: wanted {want}, got {got}");
}

/// <summary>A minimal player: walks by its own seat.</summary>
public sealed class Walker : MonoBehaviour
{
    CoopEntity me;
    void Awake() => me = GetComponent<CoopEntity>();
    void Update() { var i = me.Input; transform.position += new Vector3(i.MoveX, 0, i.MoveY) * (5f * Time.deltaTime); }
}

public sealed class Brain : MonoBehaviour { public int Thoughts; void Update() => Thoughts++; }

static class SimTests
{
    static void Check(bool ok, string what) => SimProgram.Check(ok, what);
    static void Same<T>(T want, T got, string what) => SimProgram.Same(want, got, what);

    const string Four = "\"gameId\":\"sim\",\"maxPlayers\":4,\"modes\":{\"controllers\":true,\"lan\":true},\"playerPrefab\":\"Hero\",\"scenes\":{\"game\":\"Level\",\"lobby\":\"Title\"}";

    static CoopEntity Prefab(string name, params Type[] scripts)
    {
        var g = new GameObject(name) { };
        g.SetActive(false);
        UnityEngine.Object.DontDestroyOnLoad(g);
        var e = g.AddComponent<CoopEntity>();
        foreach (var s in scripts) { var b = (Behaviour)g.AddComponent(s); if (s != typeof(CoopHealth)) e.ownerOnly.Add(b); }
        return e;
    }

    static void Play(string config)
    {
        Keyboard.current = new Keyboard();
        Pointer.current = Mouse.current = new Mouse();
        Gamepad.all.Clear();
        SceneManager.LoadSeconds = 0.1;
        SceneManager.Scenes.Clear();
        SceneManager.Scenes["Title"] = () => { };
        SceneManager.Scenes["Level"] = Level;
        SceneManager.Scenes["Cave"] = () => Spawn("Bat", 9);
        Resources.All["EasyCoop/config"] = new TextAsset { text = "{" + config + "}" };
        Engine.Boot("Title");
        var hero = Prefab("Hero", typeof(Walker), typeof(CoopHealth));
        hero.GetComponent<CoopHealth>().stopWhenDown = new Behaviour[] { hero.GetComponent<Walker>() };
        Coop.Manager.View.AddPrefab(hero);
        Coop.Manager.View.AddPrefab(Prefab("Bullet"));
        Frames(2);
    }

    static void Level()
    {
        for (int i = 0; i < 4; i++) new GameObject("Start " + i, typeof(CoopSpawnPoint)).transform.position = new Vector3(i * 2, 0, 0);
        Spawn("Ogre", 5);
        Spawn("Chest", 7);
    }

    static CoopEntity Spawn(string name, float x)
    {
        var g = new GameObject(name, typeof(CoopEntity), typeof(Brain));
        g.transform.position = new Vector3(x, 0, 0);
        g.GetComponent<CoopEntity>().ownerOnly.Add(g.GetComponent<Brain>());
        return g.GetComponent<CoopEntity>();
    }

    static void Frames(int n) { for (int i = 0; i < n; i++) { GUI.Seen.Clear(); Engine.Frame(); } }
    static void Seconds(double s) => Frames((int)(s * 60));

    static void Until(Func<bool> done, string what, double seconds = 10, Action each = null)
    {
        for (int i = 0; i < seconds * 60; i++) { if (done()) return; each?.Invoke(); Frames(1); }
        Check(false, "never happened: " + what);
    }

    static void Click(string label)
    {
        Frames(1);
        var found = GUI.Seen.LastOrDefault(s => s.text.StartsWith(label));
        Check(found.text != null, $"there's a \"{label}\" button among: {string.Join(" | ", GUI.Seen.Select(s => s.text))}");
        var c = found.at.center;
        Pointer.current.position.Value = new Vector2(c.x, 720 - c.y);
        Pointer.current.press.Tap();
        Frames(1);
    }

    static Gamepad Pad() { var p = new Gamepad(); Gamepad.all.Add(p); InputSystem.Raise(p, InputDeviceChange.Added); return p; }
    static CoopEntity Named(string kind) => Coop.Entities.FirstOrDefault(e => e.Thing.Kind == kind || e.Thing.Kind.Contains("/" + kind + "#"));

    static void StartTwo(Gamepad pad)
    {
        Click("PLAY HERE");
        Keyboard.current.spaceKey.Tap(); Frames(1);
        pad.buttonSouth.Tap(); Frames(1);
        Same(2, Coop.Session.Seats.Count, "seats taken");
        Keyboard.current.spaceKey.Tap(); Frames(1);
        pad.buttonSouth.Tap(); Frames(2);
        pad.buttonSouth.Tap(); // both are ready: once more starts it
        Until(() => Coop.Playing && Coop.Entities.Count == 4, "the game with two heroes, the ogre and the chest");
    }

    public static void TwoOnASofa()
    {
        Play(Four);
        int entered = 0, readies = 0;
        Coop.PlayerEntered += _ => entered++;
        Coop.GameReady += () => readies++;
        var pad = Pad();
        StartTwo(pad);
        Same(1, readies, "GameReady once");
        Same(2, entered, "PlayerEntered per player");
        var seats = Coop.Players.ToList();
        var a = Coop.PlayerOf(seats[0]);
        var b = Coop.PlayerOf(seats[1]);
        Check(Math.Abs(a.transform.position.x - b.transform.position.x) > 1, "each at their own spawn point");
        float ax = a.transform.position.x, bz = b.transform.position.z;
        Keyboard.current.dKey.Press();
        pad.leftStick.Value = new Vector2(0, 1);
        Seconds(1);
        Check(a.transform.position.x > ax + 4, "the keyboard moves the first");
        Check(b.transform.position.z > bz + 4, "the pad moves the second");
        Check(Math.Abs(b.transform.position.x - 2) < 0.1f, "and only the second");
        Keyboard.current.dKey.Release();

        // Pausing stops everyone's clock, and the menu brings it back.
        Keyboard.current.escapeKey.Tap(); Frames(2);
        Click("PAUSE");
        Same(0f, Time.timeScale, "paused");
        Click("RESUME");
        Same(1f, Time.timeScale, "running again");

        // A pad's battery dies, and it comes back.
        pad.leftStick.Value = default;
        Gamepad.all.Remove(pad);
        InputSystem.Raise(pad, InputDeviceChange.Disconnected);
        Frames(2);
        Check(!seats[1].Here, "away");
        Gamepad.all.Add(pad);
        InputSystem.Raise(pad, InputDeviceChange.Reconnected);
        Frames(2);
        Check(seats[1].Here, "back in the same seat");

        // A third drops in with the game running.
        var third = Pad();
        third.buttonSouth.Tap();
        Until(() => Coop.Entities.Count == 5, "a third hero");
        Same(3, entered, "PlayerEntered for the one who dropped in");
    }

    public static void MenuByMouse()
    {
        Play(Four);
        Click("GAMES ON THIS NETWORK");
        Keyboard.current.Type("10.0.0.7x\b");
        Frames(1);
        Check(GUI.Seen.Any(s => s.text == "10.0.0.7_"), "the address is typed");
        Click("BACK");
        Click("PLAY HERE");
        Click("+ BOT"); Click("+ BOT");
        Same(2, Coop.Session.Seats.Count, "two bots");
        Click("- BOT");
        Same(1, Coop.Session.Seats.Count, "one bot");
        Click("BACK");
        Same(0, Coop.Session.Seats.Count, "all gone");
        Click("PLAY HERE");
        Until(() => true, "");
    }

    public static void MenuFromAButton()
    {
        Play(Four + ",\"menu\":\"button\"");
        Frames(2);
        Same(0, GUI.Seen.Count, "nothing on the game's own title screen");
        CoopMenu.Show();
        Frames(2);
        Check(GUI.Seen.Count > 0, "up when asked");
        Click("BACK");
        Frames(1);
        Same(0, GUI.Seen.Count, "gone again");
        Check(Coop.PlaySolo(), "solo from the game's own button");
        Until(() => Coop.Entities.Count == 3, "one hero, the ogre and the chest");
        Same(1, Coop.PlayerCount, "a party of one");
        Keyboard.current.escapeKey.Tap(); Frames(2);
        Same(0, GUI.Seen.Count, "its own pause screen, not ours");
        Coop.Session.EndGame("LOST"); Frames(2);
        Same(0, GUI.Seen.Count, "and its own end");
        Coop.Session.ReturnToLobby();
        CoopMenu.Show();
        Click("PLAY HERE");
    }

    public static void SoloHasEveryDevice()
    {
        Play(Four + ",\"menu\":\"button\"");
        var pad = Pad();
        for (int round = 0; round < 2; round++)
        {
            Check(Coop.PlaySolo(), "starts");
            Until(() => Coop.Entities.Count == 3, "in");
            var me = Coop.PlayerOf(Coop.Players.First());
            Same(0f, me.transform.position.x, "always from the first place");
            foreach (var press in new Action<bool>[] { on => Hold(Keyboard.current.rightArrowKey, on), on => Hold(Keyboard.current.dKey, on), on => pad.leftStick.Value = new Vector2(on ? 1 : 0, 0) })
            {
                float x = me.transform.position.x;
                press(true); Seconds(0.5); press(false); Frames(2);
                Check(me.transform.position.x > x + 2, "arrows, WASD and a pad all move the one player");
            }
            pad.buttonSouth.Tap(); Seconds(0.2);
            Same(1, Coop.PlayerCount, "a pad's A doesn't bring in a second");
            Coop.Session.ReturnToLobby();
            Seconds(0.5);
        }
    }

    static void Hold(UnityEngine.InputSystem.Controls.ButtonControl b, bool on) { if (on) b.Press(); else b.Release(); }

    public static void ClosingTheMenuIsNotForTheTitle()
    {
        Play(Four + ",\"menu\":\"button\"");
        Check(!CoopMenu.InCharge, "the title has the keys");
        CoopMenu.Show();
        Click("BACK");
        Check(!CoopMenu.Open && CoopMenu.InCharge, "gone, but this press was still ours");
        Frames(2);
        Check(!CoopMenu.InCharge, "the title again");
    }

    public static void HitsInALoop()
    {
        Play(Four);
        Coop.PlaySolo();
        Until(() => Coop.Entities.Count == 3, "in");
        for (int i = 0; i < 5; i++) Coop.Spawn("Bullet", default, Quaternion.identity).Asked += (what, v, peer) => Coop.Despawn(Coop.Entities.First(e => e.Thing.Kind == "Bullet"));
        foreach (var e in Coop.Entities) if (e.Thing.Kind == "Bullet") e.Ask("hit");
        Same(3, Coop.Entities.Count, "all shot, and the loop didn't trip over it");
    }

    public static void EndAndPlayAgain()
    {
        Play(Four);
        StartTwo(Pad());
        var chest = Named("Chest");
        Coop.Despawn(chest);
        UnityEngine.Object.Destroy(Named("Ogre").gameObject); // plain Destroy on the host counts too
        Frames(3);
        Same(2, Coop.Entities.Count, "both are gone");
        Coop.Session.EndGame("YOU WIN");
        Frames(2);
        Check(GUI.Seen.Any(s => s.text == "YOU WIN"), "the result");
        Click("PLAY AGAIN");
        Seconds(0.5);
        Same(CoopPhase.Lobby, Coop.Session.Phase, "back in the lobby");
        Same(0, Coop.Entities.Count, "nothing left");
        foreach (var s in Coop.Session.Seats.All) Coop.Session.SetReady(s, true);
        Check(Coop.Session.StartGame(), "again");
        Until(() => Coop.Entities.Count == 4, "a fresh level");
    }

    public static void ReplayWithoutScenes()
    {
        // A game that stays in one scene: what was placed in it comes back for the next round, where it was.
        Play(Four.Replace("\"Level\"", "\"\"").Replace("\"lobby\":\"Title\"", "\"lobby\":\"\""));
        var ogre = Spawn("Ogre", 5);
        Coop.PlaySolo();
        Until(() => Coop.Entities.Count == 2, "a hero and the ogre");
        ogre.transform.position = new Vector3(50, 0, 0);
        Coop.Despawn(ogre);
        Frames(2);
        Check(ogre != null && !ogre.gameObject.activeSelf, "hidden, not destroyed");
        Coop.Session.EndGame(""); Frames(2);
        Coop.Session.ReturnToLobby(); Frames(2);
        foreach (var s in Coop.Session.Seats.All) Coop.Session.SetReady(s, true);
        Coop.Session.StartGame();
        Until(() => Coop.Entities.Count == 2, "both again");
        Check(ogre.gameObject.activeSelf && Math.Abs(ogre.transform.position.x - 5) < 0.01f, "the ogre's back where it started");
    }

    public static void ReviveAndWipe()
    {
        Play(Four);
        StartTwo(Pad());
        var seats = Coop.Players.ToList();
        var a = Coop.PlayerOf(seats[0]).GetComponent<CoopHealth>();
        var b = Coop.PlayerOf(seats[1]).GetComponent<CoopHealth>();
        var lives = new List<PartyLife>();
        a.LifeChanged += lives.Add;
        a.Hurt(40);
        Same(60f, a.Health, "hurt");
        b.transform.position = new Vector3(100, 0, 0);
        a.Hurt(500);
        Same(PartyLife.Down, a.Life, "down");
        Check(Coop.NearestPlayer(default) == b.GetComponent<CoopEntity>(), "enemies go for the one who's up");
        Seconds(1);
        Same(0f, a.Revive, "nobody near");
        b.transform.position = a.transform.position;
        Until(() => a.IsUp, "helped up", 10);
        Check(a.Health > 0, "with some health");
        Same("Down,Up", string.Join(",", lives), "LifeChanged");
        a.Hurt(500); b.Hurt(500);
        Seconds(0.2);
        Same(CoopPhase.Ended, Coop.Session.Phase, "with everyone down it's over");
    }

    public static void NextLevel()
    {
        Play(Four);
        StartTwo(Pad());
        Coop.PlayerOf(Coop.Players.First()).GetComponent<CoopHealth>().Hurt(30);
        int entered = 0;
        Coop.PlayerEntered += _ => entered++;
        Coop.LoadScene("Cave");
        Until(() => Named("Bat") != null && Coop.Entities.Count == 3, "the cave: two heroes and a bat");
        Same(2, entered, "everyone comes in again");
        Same(100f, Coop.PlayerOf(Coop.Players.First()).GetComponent<CoopHealth>().Health, "with fresh health");
        Same(CoopPhase.Playing, Coop.Session.Phase, "still the same game");
        Coop.LoadScene("Cave");
        Seconds(1);
        Same(3, Coop.Entities.Count, "a restart of the same level");
    }

    // ---------- Online: one side in "Unity", the other a bare session ----------

    static CoopSession Other() => new CoopSession(CoopConfig.Parse("{" + Four + "}"), "other");

    static void UntilBoth(FakeNet net, CoopSession other, Func<bool> done, string what, double seconds = 10) =>
        Until(done, what, seconds, () => { net.Now = Time.Now; other.Tick(Time.Now); });

    static void BothFor(FakeNet net, CoopSession other, double seconds) { for (int i = 0; i < seconds * 60; i++) { net.Now = Time.Now; other.Tick(Time.Now); Frames(1); } }

    public static void HostForAnother()
    {
        Play(Four);
        var net = new FakeNet { Now = Time.Now };
        Check(Coop.Session.HostOnline(net.Host(), out _), "opens");
        var other = Other();
        Check(other.JoinOnline(net.Join(), out _), "joins");
        UntilBoth(net, other, () => other.Joined, "welcome");
        Click("PLAY HERE");
        Keyboard.current.spaceKey.Tap(); Frames(1);
        Keyboard.current.spaceKey.Tap(); Frames(1);
        other.Join(SeatSource.Pad, "pad:1", "FRIEND");
        UntilBoth(net, other, () => other.Seats.Count == 2, "both see two");
        other.SetReady(other.Seats.All.First(s => s.Name == "FRIEND"), true);
        bool arrived = false;
        other.GameStarted += () => { };
        UntilBoth(net, other, () => Coop.Session.StartBlocker == "", "ready");
        Coop.Session.StartGame();
        BothFor(net, other, 2);
        Same(0, Coop.Entities.Count(e => e.Thing.Kind == "Hero"), "nobody comes in before the other PC has loaded");
        other.Arrive("game " + other.GameNumber);
        arrived = true;
        UntilBoth(net, other, () => arrived && other.World.Things.Count(t => t.Kind == "Hero") == 2, "heroes on the other PC");
        Same(4, other.World.Count, "and the ogre and chest");

        // The friend's hero follows their PC; its controller is off here.
        var theirs = other.World.Things.First(t => t.Mine);
        var here = Coop.Entities.First(e => e.Thing.Id == theirs.Id);
        Check(!here.GetComponent<Walker>().enabled && !here.IsMine, "their controller doesn't run here");
        var pose = theirs.Pose;
        for (int i = 0; i < 60; i++) { pose.X += 0.1f; theirs.Move(pose); BothFor(net, other, 1 / 60.0); }
        BothFor(net, other, 0.6);
        Check(Math.Abs(here.transform.position.x - pose.X) < 0.05f, "it follows");

        // They ask the host to hurt the ogre, and to hurt themselves.
        double asked = 0;
        Named("Ogre").Asked += (what, v, peer) => { if (what == "hit") asked = v; };
        other.World.Things.First(t => t.Kind.Contains("Ogre")).Ask("hit", 5);
        theirs.Ask("hurt", 30);
        UntilBoth(net, other, () => asked == 5 && theirs.Num("hp") == 70, "asked, and the health came back");

        // They go down and vanish. The host runs their hero now, and it stays down.
        theirs.Ask("hurt", 500);
        UntilBoth(net, other, () => !here.GetComponent<CoopHealth>().IsUp, "down");
        other.LeaveOnline();
        UntilBoth(net, other, () => here == null || here.IsMine, "their hero isn't left hanging", 5);
        Check(here != null && !here.GetComponent<Walker>().enabled, "a body that's down doesn't walk");
    }

    public static void JoinAnother()
    {
        Play(Four);
        var net = new FakeNet { Now = Time.Now };
        var host = Other();
        host.HostOnline(net.Host(), out _);
        Check(Coop.Session.JoinOnline(net.Join(), out _), "joins");
        UntilBoth(net, host, () => Coop.Session.Joined, "welcome");
        Frames(1);
        Check(GUI.Seen.Any(s => s.text == "LEAVE"), "the lobby, as a guest");
        Keyboard.current.spaceKey.Tap(); Frames(1);
        UntilBoth(net, host, () => Coop.Session.Seats.Count == 1, "a seat");
        Keyboard.current.spaceKey.Tap(); Frames(1);
        UntilBoth(net, host, () => host.StartBlocker == "", "ready");
        host.StartGame();
        // The host's level has the ogre but the chest is already open and gone.
        var ogre = host.World.Spawn("scene:Level/Ogre#0", new CoopPose { X = 6, Qw = 1 });
        UntilBoth(net, host, () => host.EveryoneArrived("game 1"), "this PC says it has loaded");
        var hero = host.World.Spawn("Hero", new CoopPose { X = 1, Qw = 1 }, 1);
        UntilBoth(net, host, () => Coop.Entities.Count == 2, "hero and ogre");
        var body = Named("Ogre");
        Check(!body.GetComponent<Brain>().enabled, "the ogre doesn't think here");
        Check(Math.Abs(body.transform.position.x - 6) < 0.01f, "it's where the host has it");
        Check(UnityEngine.Object.FindObjectsOfType<Brain>().Length == 1, "the chest that's gone at the host is hidden");
        Keyboard.current.dKey.Press();
        float from = Coop.PlayerOf(Coop.Players.First()).transform.position.x;
        BothFor(net, host, 1);
        Keyboard.current.dKey.Release();
        BothFor(net, host, 0.5);
        Check(Coop.PlayerOf(Coop.Players.First()).transform.position.x > from + 4, "walks here at once");
        Check(host.World.Find(hero.Id).Pose.X > from + 4, "and at the host");
        host.World.Set(hero, "hp", 12);
        host.World.Set(hero, "life", 1);
        UntilBoth(net, host, () => !Coop.PlayerOf(Coop.Players.First()).GetComponent<CoopHealth>().IsUp, "down when the host says so");
        host.World.Teleport(hero, new CoopPose { X = -30, Qw = 1 });
        UntilBoth(net, host, () => Coop.PlayerOf(Coop.Players.First()).transform.position.x < -29, "moved by the host");
        host.World.Despawn(ogre);
        UntilBoth(net, host, () => Coop.Entities.Count == 1, "the ogre dies here too");
        host.World.Set(host.World.Game, "$scene", "1/Cave"); // what Coop.LoadScene does
        host.World.Despawn(hero);
        UntilBoth(net, host, () => host.EveryoneArrived("scene 1/1/Cave"), "follows to the next level");
        host.LeaveOnline();
        UntilBoth(net, host, () => !Coop.Session.IsOnline, "the host is gone");
        Frames(2);
        Check(Coop.Manager.Notice.Length > 0 && GUI.Seen.Any(s => s.text.StartsWith("PLAY HERE")), "said so, back at the first page");
    }

    public static void JoinLate()
    {
        Play(Four);
        var net = new FakeNet { Now = Time.Now };
        var host = Other();
        host.HostOnline(net.Host(), out _);
        var first = host.Join(SeatSource.Keyboard, "keyboard");
        host.SetReady(first, true);
        host.StartGame();
        host.World.Set(host.World.Game, "$scene", "1/Cave");
        host.World.Spawn("Hero", new CoopPose { X = 3, Qw = 1 }, first.Id);
        Check(Coop.Session.JoinOnline(net.Join(), out _), "joins");
        int entered = 0;
        Coop.PlayerEntered += _ => entered++;
        UntilBoth(net, host, () => Coop.Playing && Coop.Entities.Count == 1 && host.EveryoneArrived("scene 1/1/Cave"), "in the second level with everyone");
        Same(1, entered, "the player who was there, once");
    }

    public static void OrbRushPlays()
    {
        Play("\"gameId\":\"orbs\",\"modes\":{\"controllers\":true},\"scaling\":{\"orbs\":0.5}");
        new GameObject("Game", typeof(OrbRush));
        Frames(2);
        Coop.PlaySolo();
        Until(() => Coop.Entities.Count(e => e.Thing.Kind == "Orb") == 12, "orbs");
        var player = Coop.PlayerOf(Coop.Players.First());
        Check(player != null && player.Thing.Kind == "OrbPlayer", "a player");
        foreach (var c in Coop.Entities.Where(e => e.Thing.Kind == "Chaser").ToList()) Coop.Despawn(c);
        Until(() => Coop.Session.Phase == CoopPhase.Ended, "all found", 30, () =>
        {
            var orb = Named("Orb");
            if (orb != null) player.transform.position = orb.transform.position;
        });
        Same("ALL ORBS FOUND!", Coop.Session.Result, "won");
    }

    public static void OrbChasersBite()
    {
        Play("\"gameId\":\"orbs\",\"modes\":{\"controllers\":true}");
        new GameObject("Game", typeof(OrbRush));
        Frames(2);
        Coop.PlaySolo();
        Until(() => Coop.Session.Phase == CoopPhase.Ended, "standing still is a bad idea", 40);
        Same("GAME OVER", Coop.Session.Result, "lost");
    }

    public static void DiceAtOneKeyboard()
    {
        Play(System.IO.File.ReadAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "../../../../../examples/dice-party-dotnet/easycoop.json")).Trim().TrimStart('{').TrimEnd('}'));
        new GameObject("Table", typeof(DiceParty.DiceTable));
        Frames(1);
        Check(Coop.PlaySolo(), "starts");
        Until(() => CoopTurnPanel.Current() != null, "a turn");
        int before = Coop.Session.Commands.Moves.Count;
        for (int i = 0; i < 40 && Coop.Playing; i++) { Keyboard.current[Key.Digit1 + i % 3].Tap(); Frames(3); }
        Check(Coop.Session.Commands.Moves.Count > before + 2, "number keys play");
        Check(!GUI.Seen.Any(s => s.text == null), "drawn");
    }

    public static void SplitScreen()
    {
        Play(Four);
        SceneManager.Scenes["Level"] = () => { Level(); new GameObject("Camera", typeof(Camera), typeof(AudioListener), typeof(CoopCamera), typeof(CoopSplitScreen)) { tag = "MainCamera" }.transform.rotation = Quaternion.Euler(60, 0, 0); };
        StartTwo(Pad());
        Frames(3);
        var cameras = UnityEngine.Object.FindObjectsOfType<Camera>();
        Same(2, cameras.Length, "a camera each");
        Same(1, UnityEngine.Object.FindObjectsOfType<AudioListener>().Length, "one pair of ears");
        Check(cameras[0].rect.width == 0.5f && cameras[1].rect.x == 0.5f, "side by side");
        Check(cameras[0].GetComponent<CoopCamera>().only != cameras[1].GetComponent<CoopCamera>().only, "each on their own player");
    }
}
