using System;
using System.Collections.Generic;
using EasyCoop;

/// <summary>A network in memory, with delay and loss, on a clock the test controls.</summary>
sealed class FakeNet
{
    public double Now, Delay = 0.04, Loss;
    readonly Random random = new Random(7);
    Link host;
    int nextPeer = 1;

    public ICoopTransport Host() => host = new Link { Net = this, IsHost = true };
    public ICoopTransport Join() => new Link { Net = this };

    public sealed class Link : ICoopTransport
    {
        public FakeNet Net;
        public bool IsHost { get; set; }
        public string Error => "";
        readonly Dictionary<int, Link> to = new Dictionary<int, Link>();
        readonly List<(double at, TransportEvent e)> inbox = new List<(double, TransportEvent)>();
        int id;

        public bool Start()
        {
            if (IsHost) return true;
            id = Net.nextPeer++;
            to[0] = Net.host;
            Net.host.to[id] = this;
            Put(new TransportEvent { Kind = TransportEventKind.Connected, Peer = 0 });
            Net.host.Put(new TransportEvent { Kind = TransportEventKind.Connected, Peer = id });
            return true;
        }

        void Put(TransportEvent e) => inbox.Add((Net.Now + Net.Delay, e));

        public void Send(int peer, byte[] data, int length, bool reliable)
        {
            if (!to.TryGetValue(peer, out var other)) return;
            if (!reliable && Net.random.NextDouble() < Net.Loss) return;
            var copy = new byte[length];
            Buffer.BlockCopy(data, 0, copy, 0, length);
            other.Put(new TransportEvent { Kind = TransportEventKind.Data, Peer = IsHost ? 0 : id, Data = copy });
        }

        public bool Poll(out TransportEvent e)
        {
            e = default;
            if (inbox.Count == 0 || inbox[0].at > Net.Now) return false;
            e = inbox[0].e;
            inbox.RemoveAt(0);
            return true;
        }

        public void Disconnect(int peer)
        {
            if (!to.TryGetValue(peer, out var other)) return;
            to.Remove(peer);
            other.to.Remove(IsHost ? 0 : id);
            other.Put(new TransportEvent { Kind = TransportEventKind.Disconnected, Peer = IsHost ? 0 : id });
            Put(new TransportEvent { Kind = TransportEventKind.Disconnected, Peer = peer });
        }

        public void Dispose() { foreach (int p in new List<int>(to.Keys)) Disconnect(p); }
    }
}
