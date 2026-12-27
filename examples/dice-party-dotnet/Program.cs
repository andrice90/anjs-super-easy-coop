using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using DiceParty;
using EasyCoop;
using EasyCoop.Couch;

/// <summary>
/// The dice game with no engine at all: the console is the TV, phones are the players, and other PCs can join over the LAN.
///   dotnet run                        host for phones (and other PCs)
///   dotnet run -- --join 192.168.1.5  watch and play from another PC (one keyboard player)
/// </summary>
static class Program
{
    static void Main(string[] args)
    {
        string Option(string name) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
        string root = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(root, "phone"))) root = Path.GetDirectoryName(root.TrimEnd('/', '\\'));
        CoopLog.Info = CoopLog.Warn = Console.WriteLine;
        CoopLog.Error = Console.Error.WriteLine;
        Console.OutputEncoding = Encoding.UTF8;

        var config = CoopConfig.Parse(File.ReadAllText(Path.Combine(root, "examples", "dice-party-dotnet", "easycoop.json")));
        using var session = new CoopSession(config);
        var rules = new DiceRules(session);
        string shown = "";
        session.Disconnected += why => { Console.WriteLine(why); Environment.Exit(0); };

        string join = Option("--join");
        LanDiscovery discovery = null;
        if (join != null)
        {
            session.JoinOnline(TcpTransport.Join(join), out _);
            bool asked = false;
            session.SeatsChanged += () => { if (!asked && session.Joined) { asked = true; session.Join(SeatSource.Keyboard, "keyboard", Option("--name") ?? "KEYBOARD"); } };
        }
        else
        {
            var bind = args.Contains("--local") ? IPAddress.Loopback : IPAddress.Any;
            if (!session.OpenCouch(Path.Combine(root, "phone"), bind)) return;
            Console.WriteLine("Scan to join, or type " + session.Couch.Url);
            Draw(QrCode.WithQuietZone(session.Couch.Url));
            var lan = TcpTransport.Host(TcpTransport.DefaultPort, bind);
            if (session.HostOnline(lan, out string error))
                discovery = LanDiscovery.Announce(config, lan.Port, () => new LanDiscovery.Game
                {
                    HostName = Environment.MachineName, Players = session.Seats.Count, MaxPlayers = config.MaxPlayers, Playing = session.Phase == CoopPhase.Playing,
                });
            else Console.WriteLine("No LAN play: " + error);
        }

        var clock = Stopwatch.StartNew();
        while (true)
        {
            session.Tick(clock.Elapsed.TotalSeconds);
            if (join != null) Keyboard(session);
            string now = Screen(session, rules);
            if (now != shown) Console.WriteLine(shown = now);
            Thread.Sleep(15);
        }
    }

    static void Keyboard(CoopSession session)
    {
        var me = session.LocalSeat("keyboard");
        if (me == null || Console.IsInputRedirected || !Console.KeyAvailable) return;
        char k = Console.ReadKey(true).KeyChar;
        if (session.Phase != CoopPhase.Playing || !me.Playing) { if (k == 'r') session.SetReady(me, !me.Ready); return; }
        int i = k - '1';
        if (i < 0 || i >= me.View.Choices.Count) return;
        var c = me.View.Choices[i];
        session.Submit(me, c.Kind, c.A, c.B);
    }

    static string Screen(CoopSession session, DiceRules rules)
    {
        var b = new StringBuilder();
        if (session.Phase != CoopPhase.Playing)
        {
            b.Append(session.Phase == CoopPhase.Ended ? "*** " + session.Result + " *** " : "LOBBY: ");
            foreach (var s in session.Seats.All) b.Append(s.Name).Append(s.Ready ? " (ready) " : " ");
            return b.Append(session.StartBlocker).ToString();
        }
        b.Append($"Round {rules.Round}  GIANT {Math.Max(0, rules.GiantHealth)}/{rules.GiantMax}  PARTY {rules.PartyHealth}/{rules.PartyMax}  {rules.Last}");
        if (!rules.Over)
            b.Append("\n  ").Append(session.Seats.Find(rules.Current.Seat)?.Name).Append(": ")
                .Append(string.Join(" ", rules.Current.Faces.Select((f, i) => f == 0 ? "-" : rules.Current.Kept[i] ? "[" + f + "]" : f.ToString())));
        var me = session.LocalSeat("keyboard");
        if (me != null && me.View.YourTurn) b.Append("\n  ").Append(string.Join("  ", me.View.Choices.Select((c, i) => (i + 1) + "=" + c.Label)));
        return b.ToString();
    }

    /// <summary>Two rows of the code per line of text, light on dark terminals and dark ones alike.</summary>
    static void Draw(bool[,] qr)
    {
        int n = qr.GetLength(0);
        var b = new StringBuilder();
        for (int y = 0; y < n; y += 2)
        {
            for (int x = 0; x < n; x++)
            {
                bool top = !qr[x, y], bottom = y + 1 >= n || !qr[x, y + 1];
                b.Append(top ? bottom ? '█' : '▀' : bottom ? '▄' : ' ');
            }
            b.Append('\n');
        }
        Console.WriteLine(b);
    }
}
