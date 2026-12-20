using System;

namespace MultiEngine.Steam
{
    /// <summary>
    /// The thin slice of Steam networking that <see cref="SteamTransport"/> needs. The real one wraps
    /// SteamNetworkingSockets relay sockets; tests plug in an in-memory fake, so the transport logic runs without Steam.
    /// Handles are opaque per-connection numbers chosen by the layer.
    /// </summary>
    public interface ISteamSocketLayer : IDisposable
    {
        ulong LocalSteamId { get; }

        void Listen();
        void Connect(ulong hostSteamId);
        bool Send(uint handle, byte[] data, int offset, int count, bool reliable);
        void Close(uint handle);
        /// <summary>Pump Steam: fires the events below on the calling thread.</summary>
        void Poll();
        void Shutdown();

        /// <summary>Host: a client finished connecting. Client: the host accepted us.</summary>
        event Action<uint, ulong> PeerConnected;
        /// <summary>The connection is gone. timedOut separates a dropped link from a clean close.</summary>
        event Action<uint, bool> PeerDisconnected;
        event Action<uint, byte[], int> MessageReceived;
    }
}
