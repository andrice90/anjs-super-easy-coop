using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace EasyCoop
{
    /// <summary>
    /// LAN play over plain TCP: no package, no service. On a home network TCP with no delay is as quick as UDP in practice,
    /// and poses are dropped rather than queued when a connection backs up. For the internet use Steam, which also gets
    /// through routers.
    /// </summary>
    public sealed class TcpTransport : ICoopTransport
    {
        public const int DefaultPort = 47770;
        const int PortsToTry = 10, MaxFrame = 1 << 20, MaxConnections = 80, ConnectTimeoutMs = 6000;
        /// <summary>Unreliable messages waiting on one connection. Past this they're dropped: newer ones are coming.</summary>
        const int MaxWaitingUnreliable = 16;

        sealed class Link
        {
            public int Peer;
            public TcpClient Client;
            public NetworkStream Stream;
            public readonly BlockingCollection<(byte[] frame, bool reliable)> Out = new BlockingCollection<(byte[], bool)>();
            public int WaitingUnreliable;
            public int Closed;
        }

        readonly string address;
        readonly IPAddress bind;
        readonly ConcurrentQueue<TransportEvent> events = new ConcurrentQueue<TransportEvent>();
        readonly ConcurrentDictionary<int, Link> links = new ConcurrentDictionary<int, Link>();
        TcpListener listener;
        int nextPeer;
        volatile bool running;

        public bool IsHost { get; }
        /// <summary>The port in use. A host moves up a port or so when another copy has the first one.</summary>
        public int Port { get; private set; }
        public string Error { get; private set; } = "";

        TcpTransport(bool host, string address, int port, IPAddress bind)
        {
            IsHost = host;
            this.address = address;
            this.bind = bind;
            Port = port;
        }

        public static TcpTransport Host(int port = DefaultPort, IPAddress bind = null) => new TcpTransport(true, null, port, bind ?? IPAddress.Any);
        /// <param name="address">An IP or a name, with ":port" at the end if it isn't the usual one.</param>
        public static TcpTransport Join(string address)
        {
            int port = DefaultPort, colon = address.LastIndexOf(':');
            if (colon > 0 && int.TryParse(address.Substring(colon + 1), out int given)) { port = given; address = address.Substring(0, colon); }
            return new TcpTransport(false, address.Trim(), port, null);
        }

        public bool Start()
        {
            running = true;
            if (!IsHost) { Spawn(Connect, "coop connect"); return true; }
            for (int i = 0; i < PortsToTry; i++)
            {
                try
                {
                    listener = new TcpListener(bind, Port + i);
                    listener.Start();
                    Port = ((IPEndPoint)listener.LocalEndpoint).Port;
                    Spawn(Accept, "coop accept");
                    return true;
                }
                catch (SocketException e) { Error = e.Message; listener = null; }
            }
            running = false;
            return false;
        }

        static void Spawn(ThreadStart body, string name) => new Thread(body) { IsBackground = true, Name = name }.Start();

        void Accept()
        {
            while (running)
            {
                TcpClient client;
                try { client = listener.AcceptTcpClient(); }
                catch (Exception e) when (e is SocketException || e is ObjectDisposedException || e is InvalidOperationException) { return; }
                if (links.Count >= MaxConnections) { client.Close(); continue; }
                Open(client, Interlocked.Increment(ref nextPeer));
            }
        }

        void Connect()
        {
            var client = new TcpClient();
            try
            {
                var trying = client.BeginConnect(address, Port, null, null);
                if (!trying.AsyncWaitHandle.WaitOne(ConnectTimeoutMs)) throw new IOException("no answer");
                client.EndConnect(trying);
                if (!running) { client.Close(); return; }
                Open(client, 0);
            }
            catch (Exception e) when (e is SocketException || e is IOException || e is ObjectDisposedException || e is ArgumentException)
            {
                client.Close();
                events.Enqueue(new TransportEvent { Kind = TransportEventKind.Disconnected, Peer = 0, Reason = "COULDN'T CONNECT (" + e.Message + ")" });
            }
        }

        void Open(TcpClient client, int peer)
        {
            client.NoDelay = true;
            client.SendTimeout = 5000;
            var link = new Link { Peer = peer, Client = client, Stream = client.GetStream() };
            links[peer] = link;
            events.Enqueue(new TransportEvent { Kind = TransportEventKind.Connected, Peer = peer });
            Spawn(() => ReadLoop(link), "coop read");
            Spawn(() => WriteLoop(link), "coop write");
        }

        void ReadLoop(Link link)
        {
            string reason = "CONNECTION LOST";
            try
            {
                var head = new byte[4];
                while (running)
                {
                    ReadExact(link.Stream, head, 4);
                    int length = head[0] | head[1] << 8 | head[2] << 16 | head[3] << 24;
                    if (length < 0 || length > MaxFrame) { reason = "NOT A GAME"; break; }
                    var data = new byte[length];
                    ReadExact(link.Stream, data, length);
                    events.Enqueue(new TransportEvent { Kind = TransportEventKind.Data, Peer = link.Peer, Data = data });
                }
            }
            catch (Exception e) when (e is IOException || e is SocketException || e is ObjectDisposedException) { }
            Close(link, reason);
        }

        void WriteLoop(Link link)
        {
            try
            {
                foreach (var (frame, reliable) in link.Out.GetConsumingEnumerable())
                {
                    if (!reliable) Interlocked.Decrement(ref link.WaitingUnreliable);
                    link.Stream.Write(frame, 0, frame.Length);
                }
            }
            catch (Exception e) when (e is IOException || e is SocketException || e is ObjectDisposedException) { }
            Close(link, "CONNECTION LOST"); // also how Disconnect ends, once the queue is empty
        }

        void Close(Link link, string reason)
        {
            if (Interlocked.Exchange(ref link.Closed, 1) != 0) return;
            links.TryRemove(link.Peer, out _);
            link.Out.CompleteAdding();
            link.Client.Close();
            events.Enqueue(new TransportEvent { Kind = TransportEventKind.Disconnected, Peer = link.Peer, Reason = reason });
        }

        static void ReadExact(Stream s, byte[] into, int count)
        {
            int got = 0;
            while (got < count)
            {
                int n = s.Read(into, got, count - got);
                if (n <= 0) throw new IOException("closed");
                got += n;
            }
        }

        public void Send(int peer, byte[] data, int length, bool reliable)
        {
            if (!links.TryGetValue(peer, out var link)) return;
            if (!reliable && Volatile.Read(ref link.WaitingUnreliable) >= MaxWaitingUnreliable) return;
            var frame = new byte[length + 4];
            frame[0] = (byte)length; frame[1] = (byte)(length >> 8); frame[2] = (byte)(length >> 16); frame[3] = (byte)(length >> 24);
            Buffer.BlockCopy(data, 0, frame, 4, length);
            if (!reliable) Interlocked.Increment(ref link.WaitingUnreliable);
            try { link.Out.Add((frame, reliable)); }
            catch (InvalidOperationException) { } // closing
        }

        public bool Poll(out TransportEvent e) => events.TryDequeue(out e);

        public void Disconnect(int peer)
        {
            if (links.TryGetValue(peer, out var link)) link.Out.CompleteAdding();
        }

        public void Dispose()
        {
            running = false;
            try { listener?.Stop(); } catch (SocketException) { }
            foreach (var link in new List<Link>(links.Values)) link.Out.CompleteAdding();
        }
    }
}
