using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace EasyCoop
{
    /// <summary>
    /// Finds games on the LAN, so nobody types an IP address. A host calls out once a second by UDP broadcast and everyone
    /// else listens. Networks that block broadcast still have joining by address.
    /// </summary>
    public sealed class LanDiscovery : IDisposable
    {
        public const int Port = 47771;
        const uint Magic = 0x45435031; // "ECP1"
        const double ForgetSeconds = 3.5;

        public struct Game
        {
            public string Address, HostName;
            public int Players, MaxPlayers;
            public bool Playing;
        }

        readonly CoopConfig config;
        readonly Func<Game> announce;
        readonly Stopwatch clock = Stopwatch.StartNew();
        readonly object gate = new object();
        readonly Dictionary<string, (Game game, double at)> heard = new Dictionary<string, (Game, double)>();
        readonly int port;
        Socket socket;
        volatile bool running;

        LanDiscovery(CoopConfig config, int port, Func<Game> announce)
        {
            this.config = config;
            this.port = port;
            this.announce = announce;
        }

        /// <param name="now">What to say about this game. Runs on a background thread, so it should only read plain fields.</param>
        public static LanDiscovery Announce(CoopConfig config, int gamePort, Func<Game> now) => new LanDiscovery(config, gamePort, now).Open();
        public static LanDiscovery Listen(CoopConfig config) => new LanDiscovery(config, 0, null).Open();

        LanDiscovery Open()
        {
            try
            {
                socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Broadcast, true);
                if (announce == null)
                {
                    // Two copies on one PC can both listen.
                    socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                    socket.Bind(new IPEndPoint(IPAddress.Any, Port));
                }
                running = true;
                new Thread(announce != null ? (ThreadStart)AnnounceLoop : ListenLoop) { IsBackground = true, Name = "coop lan" }.Start();
            }
            catch (SocketException e) { CoopLog.Warn("LAN games can't be listed: " + e.Message); }
            return this;
        }

        void AnnounceLoop()
        {
            var w = new WireWriter();
            while (running)
            {
                try
                {
                    var g = announce();
                    w.Reset().U32(Magic).Str(config.GameId).U16(config.Protocol).U16(port).Str(g.HostName).U8(g.Players).U8(g.MaxPlayers).Bool(g.Playing);
                    foreach (var to in new[] { IPAddress.Broadcast, IPAddress.Loopback })
                    {
                        try { socket.SendTo(w.Buffer, 0, w.Length, SocketFlags.None, new IPEndPoint(to, Port)); }
                        catch (SocketException) { } // no network just now
                    }
                }
                catch (ObjectDisposedException) { return; }
                Thread.Sleep(1000);
            }
        }

        void ListenLoop()
        {
            var buffer = new byte[2048];
            EndPoint from = new IPEndPoint(IPAddress.Any, 0);
            while (running)
            {
                int n;
                try { n = socket.ReceiveFrom(buffer, ref from); }
                catch (ObjectDisposedException) { return; }
                catch (SocketException) { if (!running) return; Thread.Sleep(50); continue; }
                try
                {
                    var r = new WireReader(buffer, 0, n);
                    if (r.U32() != Magic || r.Str() != config.GameId || r.U16() != config.Protocol) continue;
                    int gamePort = r.U16();
                    var g = new Game { HostName = SeatRoster.CleanName(r.Str(), "HOST"), Players = r.U8(), MaxPlayers = r.U8(), Playing = r.Bool() };
                    g.Address = ((IPEndPoint)from).Address + ":" + gamePort;
                    lock (gate) heard[g.Address] = (g, clock.Elapsed.TotalSeconds);
                }
                catch (IOException) { } // somebody else's packet
            }
        }

        /// <summary>The games heard in the last few seconds. One on this PC shows up once, not once per address it has.</summary>
        public List<Game> Games()
        {
            var list = new List<Game>();
            lock (gate)
            {
                double now = clock.Elapsed.TotalSeconds;
                foreach (var h in heard.Values) if (now - h.at < ForgetSeconds) list.Add(h.game);
            }
            list.Sort((a, b) => string.CompareOrdinal(a.Address, b.Address));
            string own = Couch.CouchServer.LanAddress();
            list.RemoveAll(g => g.Address.StartsWith("127.") && list.Exists(o => o.Address == own + g.Address.Substring(g.Address.IndexOf(':'))));
            return list;
        }

        public void Dispose()
        {
            running = false;
            socket?.Close();
        }
    }
}
