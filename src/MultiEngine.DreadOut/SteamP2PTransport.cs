using System;
using System.Collections.Generic;
using MultiEngine.Core;

namespace MultiEngine.DreadOut
{
    /// <summary>
    /// <see cref="ITransport"/> over Steam's classic P2P networking (ISteamNetworking). Peers are addressed by SteamID and
    /// Steam relays the traffic when a direct path is blocked, so nobody forwards ports. P2P has no connections of its
    /// own, so a two-message handshake (Connect, Accept) and a keep-alive make one: a peer silent for
    /// <see cref="TimeoutSeconds"/> is dropped.
    /// Every packet starts with one kind byte.
    /// </summary>
    public sealed class SteamP2PTransport : ITransport
    {
        const int P2PChannel = 7;          // our own channel number, away from anything else in the process
        const int MaxPacket = 1200;        // Steam's unreliable limit; matches UdpTransport so snapshots pack the same
        const float TimeoutSeconds = 12f, PingEvery = 1f, ConnectRetry = 1f, ConnectGiveUp = 20f;
        const int SendUnreliableNoDelay = 1, SendReliable = 2;

        enum Kind : byte { Unreliable = 0, Reliable = 1, Connect = 2, Accept = 3, Bye = 4, Ping = 5 }

        sealed class Peer
        {
            public int Id;
            public ulong SteamId;
            public float LastHeard;
            public float LastSent;
        }

        readonly Dictionary<ulong, Peer> _bySteam = new Dictionary<ulong, Peer>();
        readonly Dictionary<int, Peer> _byId = new Dictionary<int, Peer>();
        readonly byte[] _send = new byte[MaxPacket];
        readonly byte[] _recv = new byte[64 * 1024];
        readonly Func<float> _clock;
        int _nextId = 1, _maxPeers;
        bool _running;
        ulong _host;            // client: who we are connecting to
        bool _accepted;         // client: the host answered
        float _connectStarted, _lastConnectSent;

        public SteamP2PTransport(Func<float> clock, int maxPeers)
        {
            _clock = clock;
            _maxPeers = Math.Max(1, maxPeers);
            SteamApi.P2PSessionRequest += OnSessionRequest;
            SteamApi.P2PSessionFailed += OnSessionFailed;
        }

        public bool IsHost { get; private set; }
        public bool IsRunning { get { return _running; } }
        public int MaxPayload { get { return MaxPacket - 1; } }

        public event Action<int> Connected;
        public event Action<int, DisconnectReason> Disconnected;
        public event Action<int, Channel, ArraySegment<byte>> Received;

        public void StartHost(int port)
        {
            if (!SteamApi.IsReady) throw new InvalidOperationException("Steam is not running");
            Reset();
            IsHost = true;
            _running = true;
        }

        /// <summary>address is the host's SteamID64; port is not used.</summary>
        public void Connect(string address, int port)
        {
            if (!SteamApi.IsReady) throw new InvalidOperationException("Steam is not running");
            ulong id;
            if (address == null || !ulong.TryParse(address.Trim(), out id) || id == 0)
                throw new ArgumentException("Steam join needs the host's SteamID64, got '" + address + "'");
            Reset();
            IsHost = false;
            _running = true;
            _host = id;
            _connectStarted = _clock();
            SendControl(id, Kind.Connect);
            _lastConnectSent = _connectStarted;
        }

        public void Send(int connectionId, Channel channel, ArraySegment<byte> payload)
        {
            Peer p;
            if (!_running || payload.Count > MaxPayload || !_byId.TryGetValue(connectionId, out p)) return;
            bool reliable = channel == Channel.ReliableOrdered;
            _send[0] = (byte)(reliable ? Kind.Reliable : Kind.Unreliable);
            Buffer.BlockCopy(payload.Array, payload.Offset, _send, 1, payload.Count);
            Raw(p.SteamId, _send, payload.Count + 1, reliable);
            p.LastSent = _clock();
        }

        public void Disconnect(int connectionId)
        {
            Peer p;
            if (!_byId.TryGetValue(connectionId, out p)) return;
            SendControl(p.SteamId, Kind.Bye);
            Drop(p, DisconnectReason.Kicked);
        }

        public void Poll()
        {
            if (!_running || !SteamApi.IsReady) return;
            var net = SteamApi.Networking;
            uint size;
            ulong from;
            while (SteamApi.SteamAPI_ISteamNetworking_IsP2PPacketAvailable(net, out size, P2PChannel))
            {
                if (!SteamApi.SteamAPI_ISteamNetworking_ReadP2PPacket(net, _recv, (uint)_recv.Length, out size, out from, P2PChannel)) break;
                if (size < 1 || size > _recv.Length) continue;
                Handle(from, (int)size);
                if (!_running) return;
            }
            Tick();
        }

        void Handle(ulong from, int size)
        {
            var kind = (Kind)_recv[0];
            Peer p;
            _bySteam.TryGetValue(from, out p);
            float now = _clock();

            if (IsHost && kind == Kind.Connect)
            {
                if (p == null)
                {
                    if (_byId.Count >= _maxPeers) { SendControl(from, Kind.Bye); return; }
                    SteamApi.SteamAPI_ISteamNetworking_AcceptP2PSessionWithUser(SteamApi.Networking, from);
                    p = Add(from, _nextId++);
                    SendControl(from, Kind.Accept);
                    if (Connected != null) Connected(p.Id);
                    return;
                }
                SendControl(from, Kind.Accept); // our Accept was lost
                p.LastHeard = now;
                return;
            }

            if (!IsHost && kind == Kind.Accept && from == _host)
            {
                if (_accepted) return;
                _accepted = true;
                p = Add(from, 0); // a client always sees the host as connection 0
                if (Connected != null) Connected(0);
                return;
            }

            if (p == null) return; // not one of ours
            p.LastHeard = now;
            switch (kind)
            {
                case Kind.Bye:
                    Drop(p, DisconnectReason.Graceful);
                    return;
                case Kind.Unreliable:
                case Kind.Reliable:
                    if (Received != null)
                        Received(p.Id, kind == Kind.Reliable ? Channel.ReliableOrdered : Channel.Unreliable,
                            new ArraySegment<byte>(_recv, 1, size - 1));
                    return;
            }
        }

        void Tick()
        {
            float now = _clock();
            if (!IsHost && !_accepted)
            {
                if (now - _connectStarted > ConnectGiveUp)
                {
                    _running = false;
                    SteamApi.SteamAPI_ISteamNetworking_CloseP2PSessionWithUser(SteamApi.Networking, _host);
                    if (Disconnected != null) Disconnected(0, DisconnectReason.ConnectFailed);
                    return;
                }
                if (now - _lastConnectSent >= ConnectRetry) { SendControl(_host, Kind.Connect); _lastConnectSent = now; }
                return;
            }
            foreach (var p in new List<Peer>(_byId.Values))
            {
                if (now - p.LastHeard > TimeoutSeconds) { Drop(p, DisconnectReason.Timeout); if (!_running) return; continue; }
                if (now - p.LastSent >= PingEvery) SendControl(p.SteamId, Kind.Ping);
            }
        }

        public void Shutdown()
        {
            if (!_running) return;
            foreach (var p in new List<Peer>(_byId.Values))
            {
                SendControl(p.SteamId, Kind.Bye);
                SteamApi.SteamAPI_ISteamNetworking_CloseP2PSessionWithUser(SteamApi.Networking, p.SteamId);
            }
            if (!IsHost && _host != 0 && !_accepted) SteamApi.SteamAPI_ISteamNetworking_CloseP2PSessionWithUser(SteamApi.Networking, _host);
            Reset();
        }

        public void Dispose()
        {
            Shutdown();
            SteamApi.P2PSessionRequest -= OnSessionRequest;
            SteamApi.P2PSessionFailed -= OnSessionFailed;
        }

        // Steam asks before the first packet from someone new arrives: accept it while hosting, or from our host.
        void OnSessionRequest(ulong remote)
        {
            if (!_running) return;
            if (IsHost || remote == _host) SteamApi.SteamAPI_ISteamNetworking_AcceptP2PSessionWithUser(SteamApi.Networking, remote);
        }

        void OnSessionFailed(ulong remote, int error)
        {
            if (!_running) return;
            Peer p;
            if (_bySteam.TryGetValue(remote, out p)) { Drop(p, DisconnectReason.Timeout); return; }
            if (!IsHost && remote == _host && !_accepted)
            {
                _running = false;
                if (Disconnected != null) Disconnected(0, DisconnectReason.ConnectFailed);
            }
        }

        Peer Add(ulong steamId, int id)
        {
            float now = _clock();
            var p = new Peer { Id = id, SteamId = steamId, LastHeard = now, LastSent = now };
            _bySteam[steamId] = p;
            _byId[id] = p;
            return p;
        }

        void Drop(Peer p, DisconnectReason reason)
        {
            _bySteam.Remove(p.SteamId);
            _byId.Remove(p.Id);
            SteamApi.SteamAPI_ISteamNetworking_CloseP2PSessionWithUser(SteamApi.Networking, p.SteamId);
            if (!IsHost) _running = false;
            if (Disconnected != null) Disconnected(p.Id, reason);
        }

        void SendControl(ulong to, Kind kind)
        {
            var b = new[] { (byte)kind };
            Raw(to, b, 1, kind != Kind.Ping);
            Peer p;
            if (_bySteam.TryGetValue(to, out p)) p.LastSent = _clock();
        }

        static void Raw(ulong to, byte[] data, int count, bool reliable)
        {
            SteamApi.SteamAPI_ISteamNetworking_SendP2PPacket(SteamApi.Networking, to, data, (uint)count,
                reliable ? SendReliable : SendUnreliableNoDelay, P2PChannel);
        }

        void Reset()
        {
            _bySteam.Clear();
            _byId.Clear();
            _nextId = 1;
            _running = false;
            _host = 0;
            _accepted = false;
        }
    }
}
