using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace EasyCoop.Couch
{
    /// <summary>
    /// Lets a phone type game.local instead of an IP: just enough mDNS (RFC 6762) to claim one name on the LAN and answer for it.
    /// Hand-written like CouchServer, on a background thread that never touches Unity. Some phones and networks won't resolve
    /// .local, so this is only ever an extra: the IP and the QR code keep working without it.
    /// </summary>
    public sealed class CouchNameResponder : IDisposable
    {
        const string Domain = ".local";
        readonly string baseName;
        /// <summary>game.local, then game-2.local and so on, if another machine has it.</summary>
        const int MaxNames = 9;
        const int MdnsPort = 5353, MaxPacketBytes = 9000, PollMicroseconds = 50000;
        const int ProbeCount = 3, AnnounceCount = 2;
        const double ProbeGapSeconds = 0.25, AnnounceGapSeconds = 1d;
        /// <summary>The RFC's figure for host records, and its limit for a resolver that isn't mDNS-aware.</summary>
        const int HostTtl = 120, LegacyTtl = 10;
        const int TypeA = 1, TypeAaaa = 28, TypeNsec = 47, TypeAny = 255, ClassIn = 1, ClassAny = 255;
        const int TopBit = 0x8000, CacheFlush = TopBit, ResponseFlags = 0x8400;
        /// <summary>The opcode and rcode bits: both must be zero in anything we read.</summary>
        const int OpcodeAndRcode = 0x780F;
        const int HeaderBytes = 12, MaxNameJumps = 16;

        static readonly IPEndPoint Group = new IPEndPoint(IPAddress.Parse("224.0.0.251"), MdnsPort);

        /// <summary>The name once it's ours, null until then. Safe from any thread.</summary>
        public string Name => name;

        readonly IPAddress address;
        readonly byte[] addressBytes;
        readonly Stopwatch clock = Stopwatch.StartNew();
        Socket socket;
        volatile bool running;
        volatile string name;
        string candidate;
        int attempt, probesSent, announcesSent;
        double nextSendAt;

        CouchNameResponder(IPAddress address, string baseName)
        {
            this.baseName = baseName;
            candidate = baseName + Domain;
            this.address = address;
            addressBytes = address.GetAddressBytes();
        }

        /// <summary>Null if there's no way to listen. Phones still have the IP, so that's only worth a warning.</summary>
        public static CouchNameResponder TryStart(string lanAddress, string baseName)
        {
            if (!IPAddress.TryParse(lanAddress, out var ip) || IPAddress.IsLoopback(ip) || ip.AddressFamily != AddressFamily.InterNetwork) return null;
            var responder = new CouchNameResponder(ip, Clean(baseName));
            try
            {
                responder.Open();
                return responder;
            }
            catch (SocketException e)
            {
                CoopLog.Warn($"no {responder.baseName}{Domain} on this network: {e.Message}");
                responder.Dispose();
                return null;
            }
        }

        /// <summary>Letters, digits and hyphens: all a host name can have.</summary>
        static string Clean(string name)
        {
            var b = new StringBuilder();
            foreach (char c in (name ?? "").ToLowerInvariant())
                if (b.Length < 40 && ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-')) b.Append(c);
            string clean = b.ToString().Trim('-');
            return clean.Length > 0 ? clean : "game";
        }

        void Open()
        {
            socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            // Windows' own responder and browsers hold this port too. Multicast reaches everyone who shares it.
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            socket.Bind(new IPEndPoint(IPAddress.Any, MdnsPort));
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(Group.Address, address));
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, addressBytes);
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);
            nextSendAt = new Random().NextDouble() * ProbeGapSeconds; // two hosts started together shouldn't probe in step
            running = true;
            new Thread(Run) { IsBackground = true, Name = "CouchNameResponder" }.Start();
        }

        public void Dispose()
        {
            running = false;
            if (socket == null) return;
            if (name != null) Send(AddressPacket(0), Group); // TTL 0: forget this name now, the next host may be another PC
            socket.Close();
        }

        void Run()
        {
            try
            {
                var buffer = new byte[MaxPacketBytes];
                EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                while (running && candidate != null)
                {
                    SendDue();
                    if (!socket.Poll(PollMicroseconds, SelectMode.SelectRead)) continue;
                    int length;
                    try { length = socket.ReceiveFrom(buffer, ref from); }
                    catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionReset || e.SocketErrorCode == SocketError.MessageSize) { continue; }
                    // An exact copy, so a packet that lies about its contents runs off the end and throws.
                    var packet = new byte[length];
                    Array.Copy(buffer, packet, length);
                    try { OnPacket(packet, (IPEndPoint)from); }
                    catch (IndexOutOfRangeException) { } // anyone on the network can send anything
                }
            }
            catch (ObjectDisposedException) { }
            catch (SocketException) when (!running) { } // closed under the poll
            catch (Exception e) { CoopLog.Error("Name responder: " + e); } // nothing above this on a thread: a stray one must not take the game with it
        }

        void SendDue()
        {
            double now = clock.Elapsed.TotalSeconds;
            if (now < nextSendAt) return;
            if (name == null)
            {
                if (probesSent < ProbeCount)
                {
                    Send(ProbePacket(), Group);
                    probesSent++;
                    nextSendAt = now + ProbeGapSeconds;
                    return;
                }
                name = candidate;
                CoopLog.Info($"phones can also type {name}");
            }
            if (announcesSent < AnnounceCount)
            {
                Send(AddressPacket(HostTtl), Group);
                announcesSent++;
                nextSendAt = now + AnnounceGapSeconds;
            }
            else nextSendAt = double.MaxValue;
        }

        void Send(List<byte> packet, IPEndPoint to)
        {
            try { socket.SendTo(packet.ToArray(), to); }
            catch (SocketException) { } // a network blip: the next query asks again
        }

        // ---------- Reading ----------

        void OnPacket(byte[] p, IPEndPoint from)
        {
            int flags = Read16(p, 2);
            if ((flags & OpcodeAndRcode) != 0) return;
            if ((flags & TopBit) != 0)
            {
                if (name == null) OnResponseWhileProbing(p);
            }
            else if (name != null) OnQuery(p, from);
        }

        void OnQuery(byte[] p, IPEndPoint from)
        {
            int at = HeaderBytes, questions = Read16(p, 4);
            for (int i = 0; i < questions; i++)
            {
                string asked = ReadName(p, ref at);
                int type = Read16(p, at), cls = Read16(p, at + 2) & ~TopBit;
                at += 4;
                if (!asked.Equals(name, StringComparison.OrdinalIgnoreCase) || (cls != ClassIn && cls != ClassAny)) continue;
                if (type != TypeA && type != TypeAny && type != TypeAaaa) continue;
                Answer(type, Read16(p, 0), from);
            }
        }

        /// <summary>A machine that answers for the name with another address had it first. Once the name is ours this stops running: a newcomer should have probed.</summary>
        void OnResponseWhileProbing(byte[] p)
        {
            int at = HeaderBytes;
            for (int i = Read16(p, 4); i > 0; i--)
            {
                ReadName(p, ref at);
                at += 4;
            }
            for (int i = Read16(p, 6) + Read16(p, 8) + Read16(p, 10); i > 0; i--)
            {
                string owner = ReadName(p, ref at);
                int type = Read16(p, at);
                bool alive = Read16(p, at + 4) != 0 || Read16(p, at + 6) != 0;
                int dataLength = Read16(p, at + 8);
                at += 10;
                if (type == TypeA && alive && dataLength == addressBytes.Length && owner.Equals(candidate, StringComparison.OrdinalIgnoreCase) && !IsOurAddress(p, at))
                {
                    NextCandidate();
                    return;
                }
                at += dataLength;
            }
        }

        void NextCandidate()
        {
            attempt++;
            candidate = attempt < MaxNames ? $"{baseName}-{attempt + 1}{Domain}" : null;
            if (candidate == null) CoopLog.Warn($"every {baseName}{Domain} name is taken on this network");
            probesSent = 0;
            nextSendAt = clock.Elapsed.TotalSeconds + ProbeGapSeconds;
        }

        bool IsOurAddress(byte[] p, int at)
        {
            for (int i = 0; i < addressBytes.Length; i++)
                if (p[at + i] != addressBytes[i]) return false;
            return true;
        }

        static int Read16(byte[] p, int at) => (p[at] << 8) | p[at + 1];

        static string ReadName(byte[] p, ref int at)
        {
            var text = new StringBuilder(32);
            int cursor = at, jumps = 0;
            bool jumped = false;
            while (true)
            {
                int length = p[cursor];
                if (length == 0) { cursor++; break; }
                if ((length & 0xC0) == 0xC0)
                {
                    if (++jumps > MaxNameJumps) throw new IndexOutOfRangeException("a name that points at itself");
                    int target = ((length & 0x3F) << 8) | p[cursor + 1];
                    if (!jumped) at = cursor + 2;
                    jumped = true;
                    cursor = target;
                    continue;
                }
                if (cursor + length >= p.Length) throw new IndexOutOfRangeException("a label past the end");
                if (text.Length > 0) text.Append('.');
                text.Append(Encoding.ASCII.GetString(p, cursor + 1, length));
                cursor += length + 1;
            }
            if (!jumped) at = cursor;
            return text.ToString();
        }

        // ---------- Writing ----------

        void Answer(int type, int queryId, IPEndPoint from)
        {
            // A query from any other port is a plain DNS resolver sending one blind query, like Android's. It only listens
            // on that socket, so it wants a normal reply: to it alone, with its id and question back.
            bool plainResolver = from.Port != MdnsPort;
            var packet = new List<byte>(64);
            PutHeader(packet, plainResolver ? queryId : 0, ResponseFlags, plainResolver ? 1 : 0, 1, 0);
            if (plainResolver) PutQuestion(packet, name, type, ClassIn);
            int ttl = plainResolver ? LegacyTtl : HostTtl, cls = plainResolver ? ClassIn : ClassIn | CacheFlush;
            if (type == TypeAaaa) PutNoIpv6(packet, ttl, cls);
            else PutAddress(packet, name, ttl, cls);
            Send(packet, plainResolver ? from : Group);
        }

        List<byte> AddressPacket(int ttl)
        {
            var packet = new List<byte>(32);
            PutHeader(packet, 0, ResponseFlags, 0, 1, 0);
            PutAddress(packet, name, ttl, ClassIn | CacheFlush);
            return packet;
        }

        /// <summary>Asks for answers by multicast, not unicast: Windows may hand a unicast reply to another holder of the shared port.</summary>
        List<byte> ProbePacket()
        {
            var packet = new List<byte>(48);
            PutHeader(packet, 0, 0, 1, 0, 1);
            PutQuestion(packet, candidate, TypeAny, ClassIn);
            PutAddress(packet, candidate, HostTtl, ClassIn);
            return packet;
        }

        void PutAddress(List<byte> packet, string owner, int ttl, int cls)
        {
            PutRecordHead(packet, owner, TypeA, cls, ttl);
            Put16(packet, addressBytes.Length);
            packet.AddRange(addressBytes);
        }

        /// <summary>
        /// "There's an A record and nothing else." CouchServer only listens on IPv4, and a resolver told so right away doesn't
        /// sit out a timeout waiting for an IPv6 answer.
        /// </summary>
        void PutNoIpv6(List<byte> packet, int ttl, int cls)
        {
            PutRecordHead(packet, name, TypeNsec, cls, ttl);
            int lengthAt = packet.Count;
            Put16(packet, 0);
            PutName(packet, name);
            packet.Add(0); // window 0
            packet.Add(1); // one byte of bitmap
            packet.Add(0x40); // the bit for type 1, A
            int length = packet.Count - lengthAt - 2;
            packet[lengthAt] = (byte)(length >> 8);
            packet[lengthAt + 1] = (byte)length;
        }

        static void PutHeader(List<byte> packet, int id, int flags, int questions, int answers, int authority)
        {
            Put16(packet, id);
            Put16(packet, flags);
            Put16(packet, questions);
            Put16(packet, answers);
            Put16(packet, authority);
            Put16(packet, 0);
        }

        static void PutQuestion(List<byte> packet, string owner, int type, int cls)
        {
            PutName(packet, owner);
            Put16(packet, type);
            Put16(packet, cls);
        }

        static void PutRecordHead(List<byte> packet, string owner, int type, int cls, int ttl)
        {
            PutQuestion(packet, owner, type, cls);
            Put16(packet, ttl >> 16);
            Put16(packet, ttl);
        }

        static void PutName(List<byte> packet, string owner)
        {
            foreach (string label in owner.Split('.'))
            {
                packet.Add((byte)label.Length);
                packet.AddRange(Encoding.ASCII.GetBytes(label));
            }
            packet.Add(0);
        }

        static void Put16(List<byte> packet, int value)
        {
            packet.Add((byte)(value >> 8));
            packet.Add((byte)value);
        }
    }
}
