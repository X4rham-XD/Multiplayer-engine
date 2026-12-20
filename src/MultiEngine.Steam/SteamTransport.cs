using System;
using System.Collections.Generic;
using MultiEngine.Core;

namespace MultiEngine.Steam
{
    /// <summary>
    /// <see cref="ITransport"/> over Steam networking. The "address" is the host's SteamID64; the port is ignored.
    /// Steam does reliability, ordering, encryption and NAT traversal (relay fallback), so this class only maps
    /// Steam connections to the session's small integer ids and tags each message with its channel.
    /// </summary>
    public sealed class SteamTransport : ITransport
    {
        const int MaxMessage = 1200; // matches UdpTransport so NetSession packs snapshots the same way

        readonly ISteamSocketLayer _layer;
        readonly Dictionary<uint, int> _idByHandle = new Dictionary<uint, int>();
        readonly Dictionary<int, uint> _handleById = new Dictionary<int, uint>();
        readonly byte[] _sendBuf = new byte[MaxMessage + 1];
        int _nextId = 1;
        bool _running, _clientConnected;

        public SteamTransport(ISteamSocketLayer layer)
        {
            _layer = layer ?? throw new ArgumentNullException(nameof(layer));
            _layer.PeerConnected += OnPeerConnected;
            _layer.PeerDisconnected += OnPeerDisconnected;
            _layer.MessageReceived += OnMessage;
        }

        public bool IsHost { get; private set; }
        public bool IsRunning => _running;
        public int MaxPayload => MaxMessage - 1;
        public ulong LocalSteamId => _layer.LocalSteamId;

        public event Action<int> Connected;
        public event Action<int, DisconnectReason> Disconnected;
        public event Action<int, Channel, ArraySegment<byte>> Received;

        public void StartHost(int port)
        {
            Reset();
            _layer.Listen();
            IsHost = true;
            _running = true;
        }

        public void Connect(string address, int port)
        {
            if (!ulong.TryParse(address?.Trim(), out var steamId) || steamId == 0)
                throw new ArgumentException("Steam transport needs the host's SteamID64 as the address, got '" + address + "'");
            Reset();
            IsHost = false;
            _running = true;
            _layer.Connect(steamId);
        }

        public void Send(int connectionId, Channel channel, ArraySegment<byte> payload)
        {
            if (!_running || payload.Count > MaxPayload) return;
            if (!_handleById.TryGetValue(connectionId, out var handle)) return;
            _sendBuf[0] = (byte)channel;
            Buffer.BlockCopy(payload.Array, payload.Offset, _sendBuf, 1, payload.Count);
            _layer.Send(handle, _sendBuf, 0, payload.Count + 1, channel == Channel.ReliableOrdered);
        }

        public void Disconnect(int connectionId)
        {
            if (!_handleById.TryGetValue(connectionId, out var handle)) return;
            Forget(handle, connectionId);
            _layer.Close(handle);
            Disconnected?.Invoke(connectionId, DisconnectReason.Kicked);
        }

        public void Poll()
        {
            if (_running) _layer.Poll();
        }

        public void Shutdown()
        {
            if (!_running) return;
            foreach (var h in new List<uint>(_idByHandle.Keys)) _layer.Close(h);
            Reset();
            _layer.Shutdown();
        }

        public void Dispose()
        {
            Shutdown();
            _layer.PeerConnected -= OnPeerConnected;
            _layer.PeerDisconnected -= OnPeerDisconnected;
            _layer.MessageReceived -= OnMessage;
        }

        void Reset()
        {
            _idByHandle.Clear();
            _handleById.Clear();
            _nextId = 1;
            _running = false;
            _clientConnected = false;
        }

        void OnPeerConnected(uint handle, ulong steamId)
        {
            if (!_running || _idByHandle.ContainsKey(handle)) return;
            int id = IsHost ? _nextId++ : 0; // a client always sees the host as connection 0
            if (!IsHost) _clientConnected = true;
            _idByHandle[handle] = id;
            _handleById[id] = handle;
            Connected?.Invoke(id);
        }

        void OnPeerDisconnected(uint handle, bool timedOut)
        {
            if (!_running) return;
            if (!_idByHandle.TryGetValue(handle, out var id))
            {
                if (!IsHost && !_clientConnected) // the host never answered
                {
                    _running = false;
                    Disconnected?.Invoke(0, DisconnectReason.ConnectFailed);
                }
                return;
            }
            Forget(handle, id);
            if (!IsHost) _running = false;
            Disconnected?.Invoke(id, timedOut ? DisconnectReason.Timeout : DisconnectReason.Graceful);
        }

        void OnMessage(uint handle, byte[] data, int count)
        {
            if (!_running || count < 1 || !_idByHandle.TryGetValue(handle, out var id)) return;
            var channel = data[0] == (byte)Channel.ReliableOrdered ? Channel.ReliableOrdered : Channel.Unreliable;
            Received?.Invoke(id, channel, new ArraySegment<byte>(data, 1, count - 1));
        }

        void Forget(uint handle, int id)
        {
            _idByHandle.Remove(handle);
            _handleById.Remove(id);
        }
    }
}
