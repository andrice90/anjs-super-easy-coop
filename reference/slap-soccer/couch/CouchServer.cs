using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace SlapSoccer.Net
{
    /// <summary>
    /// The phones' way in: serves the page from a folder and takes one WebSocket per phone, on the LAN.
    /// Hand-written HTTP and RFC 6455 frames over TcpListener, so there's no dependency and no HttpListener differences
    /// between backends. Runs on background threads and never touches Unity: input goes straight into a PhoneControl,
    /// everything else waits in Events for the main thread (CouchDirector).
    /// </summary>
    public sealed class CouchServer : IDisposable
    {
        public enum EventKind { Text, Closed }

        public struct Event
        {
            public EventKind Kind;
            public CouchConnection Connection;
            public string Text;
        }

        /// <summary>Port 80 keeps the address short. 0 = any free one, the last resort.</summary>
        static readonly int[] Ports = { 80, 8080, 8000, 8888, 0 };
        const int MaxConnections = 32, MaxRequestBytes = 8192, MaxMessageBytes = 16384;
        const int RequestTimeoutMs = 5000;
        /// <summary>Longer than any gap in an open page's keepalive, so this only closes a dead or suspended phone.</summary>
        const int SocketIdleTimeoutMs = 15000;
        const string WebSocketGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

        const byte InputMessage = 1, PingMessage = 2;
        const int InputBytes = 8, PingBytes = 9, PongBytes = 17;
        /// <summary>The page sends movement in eighths of a CSS pixel.</summary>
        const float InputUnitsPerPixel = 8f;

        public readonly ConcurrentQueue<Event> Events = new ConcurrentQueue<Event>();
        public int Port { get; private set; }
        /// <summary>Seconds on this server's clock: what phones sync to. Safe from any thread.</summary>
        public double ClockNow => clock.Elapsed.TotalSeconds;

        readonly Stopwatch clock = Stopwatch.StartNew();
        readonly string webRoot;
        readonly HashSet<string> files;
        readonly BlockingCollection<(CouchConnection to, byte[] frame)> outgoing = new BlockingCollection<(CouchConnection, byte[])>();
        readonly ConcurrentDictionary<int, CouchConnection> connections = new ConcurrentDictionary<int, CouchConnection>();
        TcpListener listener;
        volatile bool running;
        int handlers, nextId;

        public CouchServer(string webRoot)
        {
            this.webRoot = webRoot;
            files = new HashSet<string>(StringComparer.Ordinal);
            if (!Directory.Exists(webRoot)) return;
            foreach (var path in Directory.GetFiles(webRoot, "*", SearchOption.AllDirectories))
                if (!path.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
                    files.Add(path.Substring(webRoot.Length).Replace('\\', '/').TrimStart('/'));
        }

        /// <param name="bind">The address to listen on: every interface unless given (a loopback test needs no firewall prompt).</param>
        public bool Start(IPAddress bind = null)
        {
            foreach (int port in Ports)
            {
                try
                {
                    listener = new TcpListener(bind ?? IPAddress.Any, port);
                    listener.Start();
                    Port = ((IPEndPoint)listener.LocalEndpoint).Port;
                    break;
                }
                catch (SocketException)
                {
                    listener = null;
                }
            }
            if (listener == null) return false;
            running = true;
            Spawn(AcceptLoop, "CouchServer accept");
            Spawn(SendLoop, "CouchServer send");
            return true;
        }

        public void Dispose()
        {
            running = false;
            try { listener?.Stop(); } catch (SocketException) { }
            outgoing.CompleteAdding(); // SendLoop finishes what's queued (the goodbyes), then closes the sockets
        }

        /// <summary>The address phones should use: the interface the default route leaves through. Connecting a UDP socket sends nothing.</summary>
        public static string LanAddress()
        {
            try
            {
                using (var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
                {
                    probe.Connect("8.8.8.8", 53);
                    return ((IPEndPoint)probe.LocalEndPoint).Address.ToString();
                }
            }
            catch (SocketException)
            {
                var host = Dns.GetHostEntry(Dns.GetHostName());
                var v4 = host.AddressList.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                return v4 != null ? v4.ToString() : "127.0.0.1";
            }
        }

        public void SendText(CouchConnection to, string text) => Enqueue(to, Frame(0x1, Encoding.UTF8.GetBytes(text)));

        void Enqueue(CouchConnection to, byte[] frame)
        {
            if (!running || outgoing.IsAddingCompleted) return;
            try { outgoing.Add((to, frame)); }
            catch (InvalidOperationException) { } // closed between the check and the add
        }

        static void Spawn(ThreadStart body, string name) => new Thread(body) { IsBackground = true, Name = name }.Start();

        void AcceptLoop()
        {
            while (running)
            {
                TcpClient client;
                try { client = listener.AcceptTcpClient(); }
                catch (SocketException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (InvalidOperationException) { break; } // stopped between the check and the accept
                if (Interlocked.Increment(ref handlers) > MaxConnections)
                {
                    Interlocked.Decrement(ref handlers);
                    client.Close();
                    continue;
                }
                Spawn(() => Handle(client), "CouchServer client");
            }
        }

        /// <summary>One thread sends for everyone, so a phone that stopped reading can't stall the game loop. Its write times out and it's dropped.</summary>
        void SendLoop()
        {
            try
            {
                foreach (var (to, frame) in outgoing.GetConsumingEnumerable())
                    to.Write(frame);
            }
            catch (ObjectDisposedException) { }
            catch (Exception e) { UnityEngine.Debug.LogException(e); } // nothing above this on a thread: a stray one must not take the game with it
            foreach (var c in connections.Values) c.Close();
        }

        void Handle(TcpClient client)
        {
            try
            {
                client.NoDelay = true;
                client.ReceiveTimeout = RequestTimeoutMs;
                client.SendTimeout = RequestTimeoutMs;
                var stream = client.GetStream();
                if (!ReadRequest(stream, out string path, out var headers)) return;
                if (headers.TryGetValue("upgrade", out string upgrade) && upgrade.Equals("websocket", StringComparison.OrdinalIgnoreCase))
                    ServeWebSocket(client, stream, headers);
                else
                    ServeFile(stream, path);
            }
            catch (IOException) { }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
            catch (Exception e) { UnityEngine.Debug.LogException(e); } // nothing above this on a thread: whatever a phone sends must not take the game with it
            finally
            {
                client.Close();
                Interlocked.Decrement(ref handlers);
            }
        }

        // ---------- HTTP ----------

        static bool ReadRequest(Stream stream, out string path, out Dictionary<string, string> headers)
        {
            path = null;
            headers = null;
            var bytes = new List<byte>(512);
            while (bytes.Count < MaxRequestBytes)
            {
                int b = stream.ReadByte();
                if (b < 0) return false;
                bytes.Add((byte)b);
                int n = bytes.Count;
                if (n >= 4 && bytes[n - 4] == '\r' && bytes[n - 3] == '\n' && bytes[n - 2] == '\r' && bytes[n - 1] == '\n') break;
            }
            var lines = Encoding.ASCII.GetString(bytes.ToArray()).Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0) return false;
            var request = lines[0].Split(' ');
            if (request.Length < 2 || request[0] != "GET") return false;
            int query = request[1].IndexOf('?');
            path = query >= 0 ? request[1].Substring(0, query) : request[1];
            headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon > 0) headers[lines[i].Substring(0, colon).Trim()] = lines[i].Substring(colon + 1).Trim();
            }
            return true;
        }

        void ServeFile(Stream stream, string path)
        {
            string file = path == "/" ? "index.html" : path.TrimStart('/');
            // Only names found in the folder at startup, matched exactly: nothing in a request can walk out of it.
            if (!files.Contains(file))
            {
                WriteHead(stream, "404 Not Found", "text/plain", 0);
                return;
            }
            byte[] body = File.ReadAllBytes(Path.Combine(webRoot, file));
            WriteHead(stream, "200 OK", MimeType(file), body.Length);
            stream.Write(body, 0, body.Length);
        }

        static void WriteHead(Stream stream, string status, string type, int length)
        {
            string head = $"HTTP/1.1 {status}\r\nContent-Type: {type}\r\nContent-Length: {length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
            var bytes = Encoding.ASCII.GetBytes(head);
            stream.Write(bytes, 0, bytes.Length);
        }

        static string MimeType(string file)
        {
            switch (Path.GetExtension(file).ToLowerInvariant())
            {
                case ".html": return "text/html; charset=utf-8";
                case ".js": return "text/javascript; charset=utf-8";
                case ".css": return "text/css; charset=utf-8";
                case ".png": return "image/png";
                case ".webp": return "image/webp";
                case ".jpg": return "image/jpeg";
                case ".mp4": return "video/mp4";
                case ".ttf": return "font/ttf";
                case ".wav": return "audio/wav";
                default: return "application/octet-stream";
            }
        }

        // ---------- WebSocket ----------

        void ServeWebSocket(TcpClient client, NetworkStream stream, Dictionary<string, string> headers)
        {
            // A website the player has open elsewhere can't reach in: the socket must come from a page we served.
            if (!headers.TryGetValue("sec-websocket-key", out string key) || !headers.TryGetValue("host", out string host) ||
                !headers.TryGetValue("origin", out string origin) || !Uri.TryCreate(origin, UriKind.Absolute, out var originUri) ||
                !originUri.Authority.Equals(host, StringComparison.OrdinalIgnoreCase))
            {
                WriteHead(stream, "403 Forbidden", "text/plain", 0);
                return;
            }

            string accept;
            using (var sha = SHA1.Create())
                accept = Convert.ToBase64String(sha.ComputeHash(Encoding.ASCII.GetBytes(key + WebSocketGuid)));
            var reply = Encoding.ASCII.GetBytes($"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n");
            stream.Write(reply, 0, reply.Length);

            client.ReceiveTimeout = SocketIdleTimeoutMs;
            client.SendTimeout = 2000;
            AckEverySegment(client.Client);
            var connection = new CouchConnection(Interlocked.Increment(ref nextId), client, stream);
            connections[connection.Id] = connection;
            try { ReadFrames(connection, stream); }
            finally
            {
                connections.TryRemove(connection.Id, out _);
                connection.Close();
                Events.Enqueue(new Event { Kind = EventKind.Closed, Connection = connection });
            }
        }

        /// <summary>Windows' SIO_TCP_SET_ACK_FREQUENCY: _WSAIOW(IOC_VENDOR, 23).</summary>
        const int SioTcpSetAckFrequency = unchecked((int)0x98000017);
        static int ackFrequencyFailed;

        /// <summary>
        /// ACK each segment from the phone at once instead of Windows' delayed ACK (up to 200 ms, waiting for a second segment).
        /// A phone browser that leaves Nagle on holds every small input frame until the last one is ACKed, and in a match the
        /// game sends the phone almost nothing an ACK could ride on (state only when it changes, a pong every 500 ms). Together
        /// that delivers the pad in lumps a few times a second.
        /// </summary>
        static void AckEverySegment(Socket socket)
        {
            try { socket.IOControl(SioTcpSetAckFrequency, BitConverter.GetBytes(1), null); }
            catch (Exception e) when (e is SocketException || e is NotSupportedException || e is PlatformNotSupportedException || e is InvalidOperationException)
            {
                // Not Windows, or a Windows too old for it: the default ACKs still work, only slower behind a Nagle-on phone.
                if (Interlocked.Exchange(ref ackFrequencyFailed, 1) == 0)
                    UnityEngine.Debug.Log($"[SlapSoccer] CouchServer: per-segment ACKs unavailable ({e.Message}).");
            }
        }

        void ReadFrames(CouchConnection connection, Stream stream)
        {
            var head = new byte[8];
            var mask = new byte[4];
            var payload = new byte[MaxMessageBytes];
            while (running)
            {
                ReadExact(stream, head, 2);
                bool fin = (head[0] & 0x80) != 0, masked = (head[1] & 0x80) != 0;
                int opcode = head[0] & 0x0F;
                long length = head[1] & 0x7F;
                if (length == 126)
                {
                    ReadExact(stream, head, 2);
                    length = head[0] << 8 | head[1];
                }
                else if (length == 127)
                {
                    ReadExact(stream, head, 8);
                    length = 0;
                    for (int i = 0; i < 8; i++) length = length << 8 | head[i];
                }
                // Browsers mask every frame and don't fragment messages this small. Anything else isn't our page.
                if (!masked || !fin || opcode == 0 || length < 0 || length > MaxMessageBytes) return;
                ReadExact(stream, mask, 4);
                int n = (int)length;
                ReadExact(stream, payload, n);
                for (int i = 0; i < n; i++) payload[i] ^= mask[i & 3];

                switch (opcode)
                {
                    case 0x1:
                        Events.Enqueue(new Event { Kind = EventKind.Text, Connection = connection, Text = Encoding.UTF8.GetString(payload, 0, n) });
                        break;
                    case 0x2:
                        OnBinary(connection, payload, n);
                        break;
                    case 0x8:
                        return;
                    case 0x9:
                        var pong = new byte[n];
                        Buffer.BlockCopy(payload, 0, pong, 0, n);
                        Enqueue(connection, Frame(0xA, pong));
                        break;
                }
            }
        }

        void OnBinary(CouchConnection connection, byte[] data, int length)
        {
            if (length == InputBytes && data[0] == InputMessage)
            {
                short dx = (short)(data[3] | data[4] << 8), dy = (short)(data[5] | data[6] << 8);
                connection.NoteInput();
                connection.Control?.Feed(dx / InputUnitsPerPixel, dy / InputUnitsPerPixel, data[7]);
            }
            else if (length == PingBytes && data[0] == PingMessage)
            {
                // Answered here, not on the main thread: this measures the network, not the frame rate. The page sets its clock by the time in it.
                var echo = new byte[PongBytes];
                Buffer.BlockCopy(data, 0, echo, 0, length);
                Buffer.BlockCopy(BitConverter.GetBytes(ClockNow), 0, echo, length, sizeof(double));
                Enqueue(connection, Frame(0x2, echo));
            }
        }

        static void ReadExact(Stream stream, byte[] buffer, int count)
        {
            int got = 0;
            while (got < count)
            {
                int n = stream.Read(buffer, got, count - got);
                if (n <= 0) throw new IOException("closed");
                got += n;
            }
        }

        static byte[] Frame(int opcode, byte[] payload)
        {
            int headLength = payload.Length < 126 ? 2 : 4;
            var frame = new byte[headLength + payload.Length];
            frame[0] = (byte)(0x80 | opcode);
            if (headLength == 2) frame[1] = (byte)payload.Length;
            else
            {
                frame[1] = 126;
                frame[2] = (byte)(payload.Length >> 8);
                frame[3] = (byte)payload.Length;
            }
            Buffer.BlockCopy(payload, 0, frame, headLength, payload.Length);
            return frame;
        }
    }

    /// <summary>One phone's open socket. Touched from the socket threads and the main thread.</summary>
    public sealed class CouchConnection
    {
        public readonly int Id;
        /// <summary>Set once the phone has joined; input before that is ignored.</summary>
        public volatile PhoneControl Control;

        readonly TcpClient client;
        readonly Stream stream;
        readonly Stopwatch clock = Stopwatch.StartNew();
        readonly object statsGate = new object();
        double lastInputAt;
        double worstGap;
        int inputCount;
        volatile bool closed;

        public CouchConnection(int id, TcpClient client, Stream stream)
        {
            Id = id;
            this.client = client;
            this.stream = stream;
        }

        internal void NoteInput()
        {
            lock (statsGate)
            {
                double now = clock.Elapsed.TotalSeconds;
                if (inputCount > 0 && now - lastInputAt > worstGap) worstGap = now - lastInputAt;
                lastInputAt = now;
                inputCount++;
            }
        }

        /// <summary>The longest gap between input messages and how many arrived since the last call.</summary>
        public void TakeInputStats(out float worstGapSeconds, out int count)
        {
            lock (statsGate)
            {
                worstGapSeconds = (float)worstGap;
                count = inputCount;
                worstGap = 0;
                inputCount = 0;
            }
        }

        internal void Write(byte[] frame)
        {
            if (closed) return;
            try { stream.Write(frame, 0, frame.Length); }
            catch (IOException) { Close(); }
            catch (SocketException) { Close(); }
            catch (ObjectDisposedException) { Close(); }
        }

        public void Close()
        {
            closed = true;
            try { client.Close(); } catch (SocketException) { }
        }
    }
}
