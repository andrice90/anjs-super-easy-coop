using System;
using Unity.Netcode;
using UnityEngine;

namespace SlapSoccer.Net
{
    /// <summary>
    /// Mirrors MatchManager's authority-side state to clients: score, slap counts, round-over cards,
    /// banners, slap popups and the active random match event.
    /// Lives on the in-scene "NetGame" NetworkObject next to LobbyManager.
    /// </summary>
    public class NetworkMatchSync : NetworkBehaviour
    {
        public struct ActiveEvent : INetworkSerializable, IEquatable<ActiveEvent>
        {
            public int Index;
            public double EndsAt;

            public void NetworkSerialize<T>(BufferSerializer<T> s) where T : IReaderWriter
            {
                s.SerializeValue(ref Index);
                s.SerializeValue(ref EndsAt);
            }

            public bool Equals(ActiveEvent o) => Index == o.Index && EndsAt.Equals(o.EndsAt);
        }

        /// <summary>Players an event singles out, as NetworkObjectIds (0 = nobody). BAZOOKA: A = carrier, B = target.</summary>
        public struct EventCast : INetworkSerializable, IEquatable<EventCast>
        {
            public ulong A, B;

            public void NetworkSerialize<T>(BufferSerializer<T> s) where T : IReaderWriter
            {
                s.SerializeValue(ref A);
                s.SerializeValue(ref B);
            }

            public bool Equals(EventCast o) => A == o.A && B == o.B;
        }

        /// <summary>One character's hand, in centimeters in its body space (see NetworkSlapCharacter).</summary>
        public struct HandEntry : INetworkSerializeByMemcpy
        {
            public ushort Id; // low bits of the NetworkObjectId
            public short X, Y, Z;
        }

        /// <summary>Every hand that moved since the last batch, as one message instead of one per character.</summary>
        public struct HandBatch : INetworkSerializable
        {
            public const int Capacity = 96; // 768 bytes: stays under the 1100 byte MTU, so unreliable sends don't fragment
            public byte Count;
            public HandEntry[] Items;

            public void NetworkSerialize<T>(BufferSerializer<T> s) where T : IReaderWriter
            {
                s.SerializeValue(ref Count);
                if (s.IsReader && Items == null) Items = ReceiveItems;
                for (int i = 0; i < Count; i++) s.SerializeValue(ref Items[i]);
            }
        }

        static readonly HandEntry[] ReceiveItems = new HandEntry[256];
        readonly HandEntry[] sendItems = new HandEntry[HandBatch.Capacity];
        float nextHandBatch;
        const float HandBatchSeconds = 0.04f;

        public MatchManager Match;

        readonly NetworkVariable<int> scoreBlue = new NetworkVariable<int>();
        readonly NetworkVariable<int> scoreRed = new NetworkVariable<int>();
        readonly NetworkVariable<int> slapsBlue = new NetworkVariable<int>();
        readonly NetworkVariable<int> slapsRed = new NetworkVariable<int>();
        readonly NetworkVariable<ActiveEvent> activeEvent = new NetworkVariable<ActiveEvent>(new ActiveEvent { Index = -1 });
        readonly NetworkVariable<EventCast> eventCast = new NetworkVariable<EventCast>();
        MatchEventDirector director;

        public override void OnNetworkSpawn()
        {
            if (Match == null) Match = MatchManager.Instance;
            Match.Sync = this;
            if (IsServer)
            {
                // Values survive Shutdown -> StartHost on in-scene objects: start clean.
                scoreBlue.Value = scoreRed.Value = 0;
                slapsBlue.Value = slapsRed.Value = 0;
                activeEvent.Value = new ActiveEvent { Index = -1 };
                eventCast.Value = default;
                Match.Score[0] = Match.Score[1] = 0;
                Match.Slaps[0] = Match.Slaps[1] = 0;
            }
            director = Match.GetComponent<MatchEventDirector>();
            if (director != null)
            {
                if (IsServer) director.Changed += OnEventChanged;
                else
                {
                    activeEvent.OnValueChanged += OnActiveEventChanged;
                    director.ApplyRemote(activeEvent.Value.Index, activeEvent.Value.EndsAt);
                }
            }

            if (!IsServer)
            {
                scoreBlue.OnValueChanged += OnScoreBlue;
                scoreRed.OnValueChanged += OnScoreRed;
                Match.Score[0] = scoreBlue.Value;
                Match.Score[1] = scoreRed.Value;
                Match.ResetGoalSoundBaseline(); // late joiners don't hear a goal for the existing score
                slapsBlue.OnValueChanged += OnSlapsBlue;
                slapsRed.OnValueChanged += OnSlapsRed;
                Match.Slaps[0] = slapsBlue.Value;
                Match.Slaps[1] = slapsRed.Value;
            }
        }

        public override void OnNetworkDespawn()
        {
            if (Match != null && Match.Sync == this) Match.Sync = null;
            if (director != null)
            {
                director.Changed -= OnEventChanged;
                if (!IsServer) director.ApplyRemote(-1, 0);
            }
            activeEvent.OnValueChanged -= OnActiveEventChanged;
            scoreBlue.OnValueChanged -= OnScoreBlue;
            scoreRed.OnValueChanged -= OnScoreRed;
            slapsBlue.OnValueChanged -= OnSlapsBlue;
            slapsRed.OnValueChanged -= OnSlapsRed;
        }

        void Update()
        {
            if (!IsSpawned || !IsServer || Time.time < nextHandBatch || NetworkManager.ConnectedClientsIds.Count < 2) return;
            nextHandBatch = Time.time + HandBatchSeconds;
            int n = 0;
            foreach (var c in SlapCharacter.All)
            {
                if (n == HandBatch.Capacity) break; // the rest stay due and go in the next batch
                var net = c.NetLink;
                if (net != null && net.IsSpawned && net.TakeHandEntry(out var entry)) sendItems[n++] = entry;
            }
            if (n > 0) HandsRpc(new HandBatch { Count = (byte)n, Items = sendItems });
        }

        [Rpc(SendTo.NotServer, Delivery = RpcDelivery.Unreliable, InvokePermission = RpcInvokePermission.Server)]
        void HandsRpc(HandBatch batch)
        {
            var spawned = NetworkManager.SpawnManager.SpawnedObjects;
            for (int i = 0; i < batch.Count; i++)
                if (spawned.TryGetValue(batch.Items[i].Id, out var no) && no != null && no.TryGetComponent(out NetworkSlapCharacter net))
                    net.ReceiveHand(batch.Items[i]);
        }

        void OnActiveEventChanged(ActiveEvent _, ActiveEvent e) { if (director != null) director.ApplyRemote(e.Index, e.EndsAt); }
        void OnScoreBlue(int _, int v) => Match.Score[0] = v;
        void OnScoreRed(int _, int v) => Match.Score[1] = v;
        void OnSlapsBlue(int _, int v) => Match.Slaps[0] = v;
        void OnSlapsRed(int _, int v) => Match.Slaps[1] = v;

        void OnEventChanged(int index, double endsAt)
        {
            if (IsServer) activeEvent.Value = new ActiveEvent { Index = index, EndsAt = endsAt };
        }

        public void SetScore(int blue, int red)
        {
            if (!IsServer) return;
            scoreBlue.Value = blue;
            scoreRed.Value = red;
            Match.Score[0] = blue;
            Match.Score[1] = red;
        }

        public void SetSlaps(int blue, int red)
        {
            if (!IsServer) return;
            slapsBlue.Value = blue;
            slapsRed.Value = red;
        }

        public void BroadcastGoal(int blue, int red, int team, float seconds, bool final, string scorer, bool own)
        {
            if (!IsServer) return;
            SetScore(blue, red);
            RoundOverClientRpc(team, seconds, final, new Unity.Collections.FixedString64Bytes(scorer ?? ""), own);
        }

        /// <summary>Server: corner feed line on every peer ("Sam joined RED").</summary>
        public void BroadcastToast(string text)
        {
            if (!IsServer) return;
            Match.ShowToast(text);
            ToastClientRpc(new Unity.Collections.FixedString128Bytes(text));
        }

        [Rpc(SendTo.NotServer, InvokePermission = RpcInvokePermission.Server)]
        void ToastClientRpc(Unity.Collections.FixedString128Bytes text) => Match.ShowToast(text.ToString());

        public void BroadcastBanner(string banner, float seconds)
        {
            if (IsServer) BannerClientRpc(banner, seconds);
        }

        /// <summary>exclude: the client that detected the hit and already showed it (ulong.MaxValue = nobody).</summary>
        public void BroadcastPopup(SlapEventType type, Vector3 point, ulong exclude = ulong.MaxValue)
        {
            if (!IsServer) return;
            var target = exclude == ulong.MaxValue
                ? RpcTarget.NotServer
                : RpcTarget.Not(new[] { NetworkManager.ServerClientId, exclude }, RpcTargetUse.Temp);
            PopupClientRpc((byte)type, point, target); // BaseRpcTarget converts to RpcParams
        }

        [Rpc(SendTo.NotServer, InvokePermission = RpcInvokePermission.Server)]
        void RoundOverClientRpc(int team, float seconds, bool final, Unity.Collections.FixedString64Bytes scorer, bool own) =>
            Match.ShowRoundOver(team, seconds, final, scorer.ToString(), own);

        [Rpc(SendTo.NotServer, InvokePermission = RpcInvokePermission.Server)]
        void BannerClientRpc(string banner, float seconds) => Match.ShowBanner(banner, seconds);

        [Rpc(SendTo.SpecifiedInParams, Delivery = RpcDelivery.Unreliable, InvokePermission = RpcInvokePermission.Server)]
        void PopupClientRpc(byte type, Vector3 point, RpcParams rpc) => Match.ShowPopup((SlapEventType)type, point);

        public ulong EventCastA => eventCast.Value.A;
        public ulong EventCastB => eventCast.Value.B;

        /// <summary>Server: who the active event is about (see EventCast).</summary>
        public void SetEventCast(ulong a, ulong b)
        {
            if (IsServer) eventCast.Value = new EventCast { A = a, B = b };
        }

        /// <summary>Server: a FULL-AUTO shot, so every client draws the tracer, flash and bang.</summary>
        public void BroadcastShot(ulong shooter, Vector3 muzzle, Vector3 dir)
        {
            if (IsServer) ShotClientRpc(shooter, muzzle, dir);
        }

        [Rpc(SendTo.NotServer, Delivery = RpcDelivery.Unreliable, InvokePermission = RpcInvokePermission.Server)]
        void ShotClientRpc(ulong shooter, Vector3 muzzle, Vector3 dir)
        {
            var director = MatchEventDirector.Instance;
            if (director == null || !(director.Active is BallsEvent guns)) return;
            if (!NetworkManager.SpawnManager.SpawnedObjects.TryGetValue(shooter, out var no) || no == null) return;
            guns.RemoteShot(no.GetComponent<SlapCharacter>(), muzzle, dir);
        }

        /// <summary>Server: a comic word popup on every client (MatchManager.BroadcastWord).</summary>
        public void BroadcastWord(string text, Color color, Vector3 point)
        {
            if (IsServer) WordClientRpc(new Unity.Collections.FixedString32Bytes(text), color, point);
        }

        [Rpc(SendTo.NotServer, Delivery = RpcDelivery.Unreliable, InvokePermission = RpcInvokePermission.Server)]
        void WordClientRpc(Unity.Collections.FixedString32Bytes text, Color color, Vector3 point) => Match.ShowWord(text.ToString(), color, point);

        /// <summary>Server: BAZOOKA launch thump (blast = false) or explosion, on every client.</summary>
        public void BroadcastRocket(bool blast, Vector3 point)
        {
            if (IsServer) RocketClientRpc(blast, point);
        }

        [Rpc(SendTo.NotServer, InvokePermission = RpcInvokePermission.Server)]
        void RocketClientRpc(bool blast, Vector3 point) => RocketEvent.PlayRemote(blast, point);

        /// <summary>Server: a highlight moment; every client cuts it from its own replay buffer.</summary>
        public void BroadcastHighlight(HighlightMark mark)
        {
            if (IsServer) HighlightClientRpc(mark);
        }

        [Rpc(SendTo.NotServer, InvokePermission = RpcInvokePermission.Server)]
        void HighlightClientRpc(HighlightMark mark)
        {
            if (HighlightReel.Instance != null) HighlightReel.Instance.Mark(mark);
        }
    }
}
