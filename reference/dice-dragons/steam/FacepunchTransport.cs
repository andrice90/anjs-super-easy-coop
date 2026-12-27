using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Steamworks;
using Steamworks.Data;
using Unity.Netcode;
using UnityEngine;

namespace DiceDragons.Steam
{
    /// <summary>
    /// NGO NetworkTransport over Steam Networking Sockets (relay). Ported from sloppy-farm, which adapted
    /// the Facepunch transport from Unity's multiplayer-community-contributions (MIT).
    /// Assumes <see cref="SteamSession"/> already initialized Steam.
    /// Does not call SteamClient.Shutdown — session owns Steam lifetime.
    /// </summary>
    public sealed class FacepunchTransport : NetworkTransport, IConnectionManager, ISocketManager
    {
        ConnectionManager _connectionManager;
        SocketManager _socketManager;
        Dictionary<ulong, Client> _connectedClients;
        byte[] _payloadCache = new byte[4096];

        [Tooltip("Host Steam ID to connect to as client (set before StartClient).")]
        public ulong TargetSteamId;

        LogLevel LogLevel =>
            NetworkManager.Singleton != null
                ? NetworkManager.Singleton.LogLevel
                : LogLevel.Normal;

        class Client
        {
            public SteamId SteamId;
            public Connection Connection;
        }

        public override ulong ServerClientId => 0;

        public override void Initialize(NetworkManager networkManager = null)
        {
            _connectedClients = new Dictionary<ulong, Client>();
            if (!SteamClient.IsValid)
            {
                Debug.LogError(
                    "[FacepunchTransport] SteamClient not valid. Init SteamSession first.");
            }
            else
            {
                SteamNetworkingUtils.InitRelayNetworkAccess();
                try
                {
                    // Defaults (~256 KB/s, 512 KB buffer) are tight for CLONES / GOALIE bursts with 12 players.
                    SteamNetworkingUtils.SendRateMin = 256 * 1024;
                    SteamNetworkingUtils.SendRateMax = 1024 * 1024;
                    SteamNetworkingUtils.SendBufferSize = 2 * 1024 * 1024;
                }
                catch (Exception e) { Debug.LogWarning($"[FacepunchTransport] Send rate config: {e.Message}"); }
            }
        }

        public override bool StartServer()
        {
            if (!SteamClient.IsValid)
            {
                Debug.LogError("[FacepunchTransport] Cannot StartServer — Steam not initialized.");
                return false;
            }

            _socketManager = SteamNetworkingSockets.CreateRelaySocket<SocketManager>();
            if (_socketManager == null)
            {
                Debug.LogError("[FacepunchTransport] CreateRelaySocket failed.");
                return false;
            }

            _socketManager.Interface = this;
            if (LogLevel <= LogLevel.Developer)
                Debug.Log("[FacepunchTransport] Server relay socket listening.");
            return true;
        }

        public override bool StartClient()
        {
            if (!SteamClient.IsValid)
            {
                Debug.LogError("[FacepunchTransport] Cannot StartClient — Steam not initialized.");
                return false;
            }

            if (TargetSteamId == 0)
            {
                Debug.LogError("[FacepunchTransport] TargetSteamId is 0 — set host Steam ID first.");
                return false;
            }

            _connectionManager = SteamNetworkingSockets.ConnectRelay<ConnectionManager>(TargetSteamId);
            if (_connectionManager == null)
            {
                Debug.LogError($"[FacepunchTransport] ConnectRelay to {TargetSteamId} failed.");
                return false;
            }

            _connectionManager.Interface = this;
            if (LogLevel <= LogLevel.Developer)
                Debug.Log($"[FacepunchTransport] Connecting relay to host {TargetSteamId}.");
            return true;
        }

        public override void Shutdown()
        {
            // Steam may already be torn down on application quit — never throw into NGO.
            try
            {
                try
                {
                    _connectionManager?.Close();
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"[FacepunchTransport] Connection close: {e.Message}");
                }

                try
                {
                    _socketManager?.Close();
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"[FacepunchTransport] Socket close: {e.Message}");
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[FacepunchTransport] Shutdown: {e.Message}");
            }
            finally
            {
                _connectionManager = null;
                _socketManager = null;
                _connectedClients?.Clear();
                pending.Clear();
            }
        }

        public override void DisconnectLocalClient()
        {
            _connectionManager?.Connection.Close();
        }

        public override void DisconnectRemoteClient(ulong clientId)
        {
            if (_connectedClients != null &&
                _connectedClients.TryGetValue(clientId, out var user))
            {
                user.Connection.Flush();
                user.Connection.Close();
                _connectedClients.Remove(clientId);
            }
        }

        /// <summary>Real ping, so NGO's time sync compensates latency (it ignores 0).</summary>
        public override ulong GetCurrentRtt(ulong clientId)
        {
            try
            {
                if (clientId == ServerClientId && _connectionManager != null)
                    return (ulong)Mathf.Max(0, _connectionManager.Connection.QuickStatus().Ping);
                if (_connectedClients != null && _connectedClients.TryGetValue(clientId, out var user))
                    return (ulong)Mathf.Max(0, user.Connection.QuickStatus().Ping);
            }
            catch (Exception) { }
            return 0;
        }

        float lastSendWarning;

        void CheckSend(Result r, ulong clientId, NetworkDelivery delivery)
        {
            if (r == Result.OK || Time.realtimeSinceStartup - lastSendWarning < 2f) return;
            lastSendWarning = Time.realtimeSinceStartup;
            // A failed reliable send means that peer has lost state for good (spawn, despawn, variable delta).
            if (delivery != NetworkDelivery.Unreliable && delivery != NetworkDelivery.UnreliableSequenced)
                Debug.LogError($"[FacepunchTransport] Reliable send to {clientId} failed: {r}");
            else
                Debug.LogWarning($"[FacepunchTransport] Unreliable send to {clientId} failed: {r}");
        }

        public override void Send(ulong clientId, ArraySegment<byte> data, NetworkDelivery delivery)
        {
            var sendType = ToSendType(delivery);

            if (clientId == ServerClientId)
            {
                if (_connectionManager != null)
                    CheckSend(_connectionManager.Connection.SendMessage(data.Array, data.Offset, data.Count, sendType), clientId, delivery);
                return;
            }

            if (_connectedClients != null &&
                _connectedClients.TryGetValue(clientId, out var user))
            {
                CheckSend(user.Connection.SendMessage(data.Array, data.Offset, data.Count, sendType), clientId, delivery);
            }
        }

        public override NetworkEvent PollEvent(
            out ulong clientId,
            out ArraySegment<byte> payload,
            out float receiveTime)
        {
            // Pump Steam sockets; callbacks fire InvokeOnTransportEvent.
            _connectionManager?.Receive();
            _socketManager?.Receive();

            // SteamSession also runs SteamClient.RunCallbacks — safe if both do.
            if (SteamClient.IsValid)
                SteamClient.RunCallbacks();

            clientId = 0;
            payload = default;
            receiveTime = Time.realtimeSinceStartup;
            return NetworkEvent.Nothing;
        }

        static SendType ToSendType(NetworkDelivery delivery) =>
            delivery switch
            {
                // NGO already batches per frame; Nagle would only add latency.
                NetworkDelivery.Unreliable => SendType.Unreliable | SendType.NoNagle,
                NetworkDelivery.UnreliableSequenced => SendType.Unreliable | SendType.NoNagle,
                _ => SendType.Reliable | SendType.NoNagle
            };

        void EnsurePayloadCapacity(int size)
        {
            if (_payloadCache.Length >= size)
                return;
            _payloadCache = new byte[Math.Max(_payloadCache.Length * 2, size)];
        }

        #region IConnectionManager (client → host)

        void IConnectionManager.OnConnecting(ConnectionInfo info)
        {
            if (LogLevel <= LogLevel.Developer)
                Debug.Log($"[FacepunchTransport] Connecting to {info.Identity.SteamId}.");
        }

        void IConnectionManager.OnConnected(ConnectionInfo info)
        {
            InvokeOnTransportEvent(NetworkEvent.Connect, ServerClientId, default, Time.realtimeSinceStartup);
            if (LogLevel <= LogLevel.Developer)
                Debug.Log($"[FacepunchTransport] Connected to host {info.Identity.SteamId}.");
        }

        void IConnectionManager.OnDisconnected(ConnectionInfo info)
        {
            InvokeOnTransportEvent(NetworkEvent.Disconnect, ServerClientId, default, Time.realtimeSinceStartup);
            if (LogLevel <= LogLevel.Developer)
                Debug.Log($"[FacepunchTransport] Disconnected from host {info.Identity.SteamId}.");
        }

        void IConnectionManager.OnMessage(
            IntPtr data, int size, long messageNum, long recvTime, int channel)
        {
            EnsurePayloadCapacity(size);
            Marshal.Copy(data, _payloadCache, 0, size);

            InvokeOnTransportEvent(
                NetworkEvent.Data,
                ServerClientId,
                new ArraySegment<byte>(_payloadCache, 0, size),
                Time.realtimeSinceStartup);
        }

        #endregion

        #region ISocketManager (host ← clients)

        void ISocketManager.OnConnecting(Connection connection, ConnectionInfo info)
        {
            // Only members of our Steam lobby may connect (they join the lobby before connecting).
            var lobby = SteamSession.Instance != null ? SteamSession.Instance.CurrentLobby : null;
            // Fail closed: no lobby yet (the host's lobby is still opening) means nobody is a member yet.
            if (!lobby.HasValue || !IsLobbyMember(lobby.Value, info.Identity.SteamId))
            {
                // The joiner calls StartClient right after joining the lobby; our member list may not have
                // caught up yet. Hold the connection and re-check for a few seconds (Update).
                pending.Add(new Pending { Connection = connection, SteamId = info.Identity.SteamId, Until = Time.realtimeSinceStartup + PendingSeconds });
                return;
            }
            if (LogLevel <= LogLevel.Developer)
                Debug.Log($"[FacepunchTransport] Accepting {info.Identity.SteamId}.");
            connection.Accept();
        }

        const float PendingSeconds = 8f;

        struct Pending
        {
            public Connection Connection;
            public SteamId SteamId;
            public float Until;
        }

        readonly List<Pending> pending = new List<Pending>();

        void Update()
        {
            if (pending.Count == 0) return;
            var lobby = SteamSession.Instance != null ? SteamSession.Instance.CurrentLobby : null;
            for (int i = pending.Count - 1; i >= 0; i--)
            {
                var p = pending[i];
                if (lobby.HasValue && IsLobbyMember(lobby.Value, p.SteamId))
                {
                    p.Connection.Accept();
                    pending.RemoveAt(i);
                }
                else if (Time.realtimeSinceStartup > p.Until)
                {
                    Debug.LogWarning($"[FacepunchTransport] Rejecting {p.SteamId}: not in the lobby.");
                    p.Connection.Close();
                    pending.RemoveAt(i);
                }
            }
        }

        static bool IsLobbyMember(Lobby lobby, SteamId id)
        {
            foreach (var m in lobby.Members) if (m.Id == id) return true;
            return false;
        }

        void ISocketManager.OnConnected(Connection connection, ConnectionInfo info)
        {
            if (_connectedClients == null)
                _connectedClients = new Dictionary<ulong, Client>();

            if (!_connectedClients.ContainsKey(connection.Id))
            {
                _connectedClients.Add(connection.Id, new Client
                {
                    Connection = connection,
                    SteamId = info.Identity.SteamId
                });
                InvokeOnTransportEvent(
                    NetworkEvent.Connect, connection.Id, default, Time.realtimeSinceStartup);
                if (LogLevel <= LogLevel.Developer)
                    Debug.Log($"[FacepunchTransport] Client connected {info.Identity.SteamId} id={connection.Id}");
            }
        }

        void ISocketManager.OnDisconnected(Connection connection, ConnectionInfo info)
        {
            if (_connectedClients != null && _connectedClients.Remove(connection.Id))
            {
                InvokeOnTransportEvent(
                    NetworkEvent.Disconnect, connection.Id, default, Time.realtimeSinceStartup);
                if (LogLevel <= LogLevel.Developer)
                    Debug.Log($"[FacepunchTransport] Client left {info.Identity.SteamId}");
            }
        }

        void ISocketManager.OnMessage(
            Connection connection,
            NetIdentity identity,
            IntPtr data,
            int size,
            long messageNum,
            long recvTime,
            int channel)
        {
            EnsurePayloadCapacity(size);
            Marshal.Copy(data, _payloadCache, 0, size);

            InvokeOnTransportEvent(
                NetworkEvent.Data,
                connection.Id,
                new ArraySegment<byte>(_payloadCache, 0, size),
                Time.realtimeSinceStartup);
        }

        #endregion
    }
}
