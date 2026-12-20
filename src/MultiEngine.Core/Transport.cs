using System;

namespace MultiEngine.Core
{
    public enum Channel : byte
    {
        /// <summary>Fire and forget. Used for transform/animation snapshots, where a newer one replaces a lost one.</summary>
        Unreliable = 0,
        /// <summary>Delivered once, in order. Used for joins, spawns, game events (doors, pickups, deaths).</summary>
        ReliableOrdered = 1,
    }

    public enum DisconnectReason
    {
        Graceful,
        Timeout,
        ConnectFailed,
        Kicked,
    }

    /// <summary>
    /// The transport moves bytes between a host and its clients. Connection ids are local to each side:
    /// a client always sees the host as connection 0. Implementations: <see cref="UdpTransport"/> (direct IP / LAN)
    /// and, next, a Steam Networking Messages transport for NAT traversal without port forwarding.
    /// All events fire from inside <see cref="Poll"/>, so callers stay on one thread (Unity's main thread).
    /// </summary>
    public interface ITransport : IDisposable
    {
        bool IsHost { get; }
        bool IsRunning { get; }
        int MaxPayload { get; }

        void StartHost(int port);
        void Connect(string address, int port);
        void Send(int connectionId, Channel channel, ArraySegment<byte> payload);
        void Disconnect(int connectionId);
        void Shutdown();

        /// <summary>Drain the socket, resend unacked reliable packets, run timeouts, raise events.</summary>
        void Poll();

        event Action<int> Connected;
        event Action<int, DisconnectReason> Disconnected;
        event Action<int, Channel, ArraySegment<byte>> Received;
    }
}
