using System;

namespace EasyCoop
{
    public enum TransportEventKind { Connected, Data, Disconnected }

    public struct TransportEvent
    {
        public TransportEventKind Kind;
        /// <summary>At the host: which client (1 and up). At a client: always 0, the host.</summary>
        public int Peer;
        public byte[] Data;
        public string Reason;
    }

    /// <summary>
    /// Carries bytes between the host and its clients. Everything above it is the same for LAN and Steam, so another
    /// network (EOS, a relay of your own) only needs this much written. Used from the main thread only.
    /// </summary>
    public interface ICoopTransport : IDisposable
    {
        bool IsHost { get; }
        /// <summary>Open the host's socket, or start connecting. False (with Error set) if it can't even begin.</summary>
        bool Start();
        string Error { get; }
        /// <summary>Reliable messages arrive once and in order. Unreliable ones may be dropped, and are at most MaxUnreliable long.</summary>
        void Send(int peer, byte[] data, int length, bool reliable);
        bool Poll(out TransportEvent e);
        /// <summary>What's already been sent reliably still goes out first.</summary>
        void Disconnect(int peer);
    }
}
