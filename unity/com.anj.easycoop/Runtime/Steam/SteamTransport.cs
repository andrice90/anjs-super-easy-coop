using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Steamworks;
using Steamworks.Data;
using UnityEngine;

namespace EasyCoop.Steam
{
    /// <summary>
    /// Bytes between players over Steam's relay, which gets through every home router with no port forwarding. Adapted from Slap
    /// Soccer's transport, which comes from Unity's community Facepunch transport (MIT).
    /// </summary>
    public sealed class SteamTransport : ICoopTransport, IConnectionManager, ISocketManager
    {
        /// <summary>Joining the lobby and connecting race each other: the host's list of members may lag by a moment.</summary>
        const float LobbyLagSeconds = 4f;

        struct Pending { public Connection Connection; public SteamId Who; public float Until; }

        readonly SteamId hostId;
        readonly Func<SteamId, bool> mayJoin;
        readonly Queue<TransportEvent> events = new Queue<TransportEvent>();
        readonly Dictionary<int, Connection> peers = new Dictionary<int, Connection>();
        readonly Dictionary<uint, int> peerOf = new Dictionary<uint, int>();
        readonly List<Pending> pending = new List<Pending>();
        ConnectionManager toHost;
        SocketManager listening;
        int nextPeer = 1;

        public bool IsHost { get; }
        public string Error { get; private set; } = "";

        SteamTransport(bool host, SteamId hostId, Func<SteamId, bool> mayJoin)
        {
            IsHost = host;
            this.hostId = hostId;
            this.mayJoin = mayJoin;
        }

        /// <param name="mayJoin">Is this account in our lobby? Nobody else gets in.</param>
        public static SteamTransport Host(Func<SteamId, bool> mayJoin) => new SteamTransport(true, default, mayJoin);
        public static SteamTransport Join(SteamId host) => new SteamTransport(false, host, null);

        public bool Start()
        {
            if (!SteamClient.IsValid) { Error = "STEAM ISN'T RUNNING"; return false; }
            try
            {
                if (IsHost)
                {
                    listening = SteamNetworkingSockets.CreateRelaySocket<SocketManager>();
                    listening.Interface = this;
                }
                else
                {
                    toHost = SteamNetworkingSockets.ConnectRelay<ConnectionManager>(hostId);
                    toHost.Interface = this;
                }
                return true;
            }
            catch (Exception e) { Error = "STEAM: " + e.Message; return false; }
        }

        public void Send(int peer, byte[] data, int length, bool reliable)
        {
            Connection to;
            if (!IsHost) { if (toHost == null) return; to = toHost.Connection; }
            else if (!peers.TryGetValue(peer, out to)) return;
            // The session sends a few whole messages a frame, so waiting to fill a packet would only add delay.
            var result = to.SendMessage(data, 0, length, (reliable ? SendType.Reliable : SendType.Unreliable) | SendType.NoNagle);
            if (reliable && result != Result.OK) CoopLog.Error("Steam couldn't send to peer " + peer + ": " + result);
        }

        public bool Poll(out TransportEvent e)
        {
            if (events.Count == 0)
            {
                toHost?.Receive();
                listening?.Receive();
                LetInPending();
            }
            if (events.Count > 0) { e = events.Dequeue(); return true; }
            e = default;
            return false;
        }

        public void Disconnect(int peer)
        {
            if (!peers.TryGetValue(peer, out var c)) return;
            c.Flush();
            c.Close(true); // linger: a goodbye that's on its way still arrives
            peers.Remove(peer);
            peerOf.Remove(c.Id);
        }

        public void Dispose()
        {
            try
            {
                foreach (int peer in new List<int>(peers.Keys)) Disconnect(peer);
                toHost?.Close();
                listening?.Close();
            }
            catch (Exception e) { CoopLog.Warn("Closing Steam's sockets: " + e.Message); } // Steam may be gone already when the game quits
            toHost = null;
            listening = null;
        }

        void Heard(int peer, IntPtr data, int size)
        {
            var copy = new byte[size];
            Marshal.Copy(data, copy, 0, size);
            events.Enqueue(new TransportEvent { Kind = TransportEventKind.Data, Peer = peer, Data = copy });
        }

        // ---------- At a client ----------

        void IConnectionManager.OnConnecting(ConnectionInfo info) { }
        void IConnectionManager.OnConnected(ConnectionInfo info) => events.Enqueue(new TransportEvent { Kind = TransportEventKind.Connected });
        void IConnectionManager.OnDisconnected(ConnectionInfo info) => events.Enqueue(new TransportEvent { Kind = TransportEventKind.Disconnected, Reason = "CONNECTION LOST" });
        void IConnectionManager.OnMessage(IntPtr data, int size, long number, long time, int channel) => Heard(0, data, size);

        // ---------- At the host ----------

        void ISocketManager.OnConnecting(Connection connection, ConnectionInfo info)
        {
            if (mayJoin(info.Identity.SteamId)) connection.Accept();
            else pending.Add(new Pending { Connection = connection, Who = info.Identity.SteamId, Until = Time.realtimeSinceStartup + LobbyLagSeconds });
        }

        void LetInPending()
        {
            for (int i = pending.Count - 1; i >= 0; i--)
            {
                var p = pending[i];
                if (mayJoin(p.Who)) p.Connection.Accept();
                else if (Time.realtimeSinceStartup > p.Until) p.Connection.Close();
                else continue;
                pending.RemoveAt(i);
            }
        }

        void ISocketManager.OnConnected(Connection connection, ConnectionInfo info)
        {
            if (peerOf.ContainsKey(connection.Id)) return;
            int peer = nextPeer++;
            peers[peer] = connection;
            peerOf[connection.Id] = peer;
            events.Enqueue(new TransportEvent { Kind = TransportEventKind.Connected, Peer = peer });
        }

        void ISocketManager.OnDisconnected(Connection connection, ConnectionInfo info)
        {
            if (!peerOf.TryGetValue(connection.Id, out int peer)) return;
            peerOf.Remove(connection.Id);
            peers.Remove(peer);
            connection.Close();
            events.Enqueue(new TransportEvent { Kind = TransportEventKind.Disconnected, Peer = peer });
        }

        void ISocketManager.OnMessage(Connection connection, NetIdentity identity, IntPtr data, int size, long number, long time, int channel)
        {
            if (peerOf.TryGetValue(connection.Id, out int peer)) Heard(peer, data, size);
        }
    }
}
