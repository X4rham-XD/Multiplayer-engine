using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Steamworks;
using Steamworks.Data;

namespace MultiEngine.Steam
{
    /// <summary>
    /// Real <see cref="ISteamSocketLayer"/>: SteamNetworkingSockets relay sockets (Steam Datagram Relay). Peers are
    /// found by SteamID, traffic goes peer-to-peer when NAT allows and through Valve's relays when it does not.
    /// Requires <see cref="SteamPlatform.Init"/> first.
    /// </summary>
    public sealed class FacepunchSocketLayer : ISteamSocketLayer
    {
        const int VirtualPort = 27560;
        const int ReceiveBatch = 256;

        HostSocket _host;
        ClientConnection _client;

        public ulong LocalSteamId => SteamClient.IsValid ? SteamClient.SteamId.Value : 0;

        public event Action<uint, ulong> PeerConnected;
        public event Action<uint, bool> PeerDisconnected;
        public event Action<uint, byte[], int> MessageReceived;

        public void Listen()
        {
            Shutdown();
            _host = SteamNetworkingSockets.CreateRelaySocket<HostSocket>(VirtualPort);
            if (_host == null) throw new InvalidOperationException("Steam refused to create a relay socket");
            _host.Owner = this;
        }

        public void Connect(ulong hostSteamId)
        {
            Shutdown();
            _client = SteamNetworkingSockets.ConnectRelay<ClientConnection>(hostSteamId, VirtualPort);
            if (_client == null) throw new InvalidOperationException("Steam refused to open a relay connection");
            _client.Owner = this;
            _client.Host = hostSteamId;
        }

        public bool Send(uint handle, byte[] data, int offset, int count, bool reliable)
        {
            Connection c = handle;
            var type = reliable ? SendType.Reliable : SendType.Unreliable | SendType.NoNagle;
            return c.SendMessage(data, offset, count, type) == Result.OK;
        }

        public void Close(uint handle)
        {
            Connection c = handle;
            c.Close();
        }

        public void Poll()
        {
            _host?.Receive(ReceiveBatch);
            _client?.Receive(ReceiveBatch);
        }

        public void Shutdown()
        {
            var h = _host; _host = null;
            var c = _client; _client = null;
            h?.Close();
            c?.Close();
        }

        public void Dispose() => Shutdown();

        static byte[] Copy(IntPtr data, int size)
        {
            var buf = new byte[size];
            Marshal.Copy(data, buf, 0, size);
            return buf;
        }

        static bool IsTimeout(ConnectionInfo info) =>
            info.EndReason == NetConnectionEnd.Remote_Timeout || info.EndReason == NetConnectionEnd.Misc_Timeout ||
            info.EndReason == NetConnectionEnd.Misc_RelayConnectivity || info.EndReason == NetConnectionEnd.Misc_SteamConnectivity;

        public sealed class HostSocket : SocketManager
        {
            internal FacepunchSocketLayer Owner;
            readonly HashSet<uint> _live = new HashSet<uint>();

            public override void OnConnected(Connection connection, ConnectionInfo info)
            {
                base.OnConnected(connection, info);
                _live.Add(connection.Id);
                Owner?.PeerConnected?.Invoke(connection.Id, info.Identity.SteamId.Value);
            }

            public override void OnDisconnected(Connection connection, ConnectionInfo info)
            {
                base.OnDisconnected(connection, info);
                if (_live.Remove(connection.Id)) Owner?.PeerDisconnected?.Invoke(connection.Id, IsTimeout(info));
            }

            public override void OnMessage(Connection connection, NetIdentity identity, IntPtr data, int size, long messageNum, long recvTime, int channel)
            {
                if (size > 0) Owner?.MessageReceived?.Invoke(connection.Id, Copy(data, size), size);
            }
        }

        public sealed class ClientConnection : ConnectionManager
        {
            internal FacepunchSocketLayer Owner;
            internal ulong Host;
            bool _up, _down;

            public override void OnConnected(ConnectionInfo info)
            {
                base.OnConnected(info);
                _up = true;
                Owner?.PeerConnected?.Invoke(Connection.Id, Host);
            }

            public override void OnDisconnected(ConnectionInfo info)
            {
                base.OnDisconnected(info);
                if (_down) return;
                _down = true;
                Owner?.PeerDisconnected?.Invoke(Connection.Id, _up && IsTimeout(info));
            }

            public override void OnMessage(IntPtr data, int size, long messageNum, long recvTime, int channel)
            {
                if (size > 0) Owner?.MessageReceived?.Invoke(Connection.Id, Copy(data, size), size);
            }
        }
    }
}
