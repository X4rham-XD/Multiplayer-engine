using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace MultiEngine.Core
{
    /// <summary>
    /// Dependency-free UDP transport with an unreliable channel and an acked, resent, ordered reliable channel.
    /// Non-blocking socket polled from the game loop: no threads, so nothing races Unity's main thread.
    /// </summary>
    public sealed class UdpTransport : ITransport
    {
        const uint Magic = 0x4D45_4E31; // "MEN1"
        const byte PConnectRequest = 1, PConnectAccept = 2, PUnreliable = 3, PReliable = 4, PAck = 5, PPing = 6, PDisconnect = 7;
        const int ReliableHeader = 3;
        const int MaxDatagram = 1200; // stays under typical 1280-1500 MTU after IP/UDP headers, avoids IP fragmentation
        const int ReceiveWindow = 1024;

        public double TimeoutSeconds = 10.0;
        public double KeepaliveSeconds = 1.0;
        public double ConnectRetrySeconds = 0.25;
        /// <summary>Test hook: drop this fraction of outgoing datagrams to exercise the reliable channel.</summary>
        public double SimulatedLossRate;

        public bool IsHost { get; private set; }
        public bool IsRunning => _socket != null;
        public int MaxPayload => MaxDatagram - ReliableHeader;

        public event Action<int> Connected;
        public event Action<int, DisconnectReason> Disconnected;
        public event Action<int, Channel, ArraySegment<byte>> Received;

        Socket _socket;
        readonly byte[] _recvBuf = new byte[2048];
        readonly byte[] _sendBuf = new byte[MaxDatagram + 16];
        readonly Stopwatch _clock = Stopwatch.StartNew();
        readonly Random _rng = new Random();
        readonly Dictionary<int, Peer> _peers = new Dictionary<int, Peer>();
        readonly Dictionary<EndPoint, int> _byEndpoint = new Dictionary<EndPoint, int>();
        readonly List<int> _scratch = new List<int>();
        int _nextId = 1;

        // client-side connect state
        EndPoint _connectTarget;
        double _connectStarted, _lastConnectAttempt;
        bool _connecting;

        double Now => _clock.Elapsed.TotalSeconds;

        sealed class Pending
        {
            public byte[] Datagram;
            public double FirstSent, LastSent;
            public bool Retransmitted;
        }

        sealed class Peer
        {
            public int Id;
            public EndPoint EndPoint;
            public double LastReceived, LastSent;
            public ushort NextSendSeq;
            public ushort NextExpectedSeq;
            public readonly Dictionary<ushort, Pending> Unacked = new Dictionary<ushort, Pending>();
            public readonly Dictionary<ushort, byte[]> OutOfOrder = new Dictionary<ushort, byte[]>();
            public double SmoothedRtt = 0.1;
            public double ResendInterval => Math.Max(0.05, Math.Min(1.0, SmoothedRtt * 1.5 + 0.03));
        }

        public void StartHost(int port)
        {
            EnsureStopped();
            _socket = CreateSocket(new IPEndPoint(IPAddress.Any, port));
            IsHost = true;
        }

        public void Connect(string address, int port)
        {
            EnsureStopped();
            var ip = ResolveIPv4(address);
            _socket = CreateSocket(new IPEndPoint(IPAddress.Any, 0));
            IsHost = false;
            _connectTarget = new IPEndPoint(ip, port);
            _connecting = true;
            _connectStarted = Now;
            _lastConnectAttempt = double.NegativeInfinity;
        }

        public int LocalPort => _socket == null ? 0 : ((IPEndPoint)_socket.LocalEndPoint).Port;

        public double GetRtt(int connectionId) => _peers.TryGetValue(connectionId, out var p) ? p.SmoothedRtt : -1;

        public void Send(int connectionId, Channel channel, ArraySegment<byte> payload)
        {
            if (!_peers.TryGetValue(connectionId, out var peer)) return;
            if (payload.Count > MaxPayload)
                throw new ArgumentException($"payload {payload.Count} > MaxPayload {MaxPayload}; split it at the session layer");

            if (channel == Channel.Unreliable)
            {
                _sendBuf[0] = PUnreliable;
                Buffer.BlockCopy(payload.Array, payload.Offset, _sendBuf, 1, payload.Count);
                SendRaw(peer, _sendBuf, 1 + payload.Count);
                return;
            }

            ushort seq = peer.NextSendSeq++;
            var dg = new byte[ReliableHeader + payload.Count];
            dg[0] = PReliable;
            dg[1] = (byte)seq;
            dg[2] = (byte)(seq >> 8);
            Buffer.BlockCopy(payload.Array, payload.Offset, dg, ReliableHeader, payload.Count);
            double now = Now;
            peer.Unacked[seq] = new Pending { Datagram = dg, FirstSent = now, LastSent = now };
            SendRaw(peer, dg, dg.Length);
        }

        public void Disconnect(int connectionId)
        {
            if (!_peers.TryGetValue(connectionId, out var peer)) return;
            _sendBuf[0] = PDisconnect;
            for (int i = 0; i < 3; i++) SendRaw(peer, _sendBuf, 1, ignoreLoss: true); // best effort, the timeout covers the rest
            RemovePeer(peer, DisconnectReason.Graceful);
        }

        public void Shutdown()
        {
            if (_socket == null) return;
            _scratch.Clear();
            _scratch.AddRange(_peers.Keys);
            foreach (var id in _scratch) Disconnect(id);
            _socket.Close();
            _socket = null;
            _connecting = false;
        }

        public void Dispose() => Shutdown();

        public void Poll()
        {
            if (_socket == null) return;
            double now = Now;

            ReceiveAll(now);
            if (_socket == null) return;

            if (_connecting)
            {
                if (now - _connectStarted > TimeoutSeconds)
                {
                    _connecting = false;
                    Disconnected?.Invoke(0, DisconnectReason.ConnectFailed);
                    return;
                }
                if (now - _lastConnectAttempt >= ConnectRetrySeconds)
                {
                    _lastConnectAttempt = now;
                    int n = WriteConnectRequest(_sendBuf);
                    SendTo(_connectTarget, _sendBuf, n);
                }
            }

            _scratch.Clear();
            _scratch.AddRange(_peers.Keys);
            foreach (var id in _scratch)
            {
                if (!_peers.TryGetValue(id, out var peer)) continue;
                if (now - peer.LastReceived > TimeoutSeconds)
                {
                    RemovePeer(peer, DisconnectReason.Timeout);
                    continue;
                }
                foreach (var kv in peer.Unacked)
                {
                    var p = kv.Value;
                    if (now - p.LastSent < peer.ResendInterval) continue;
                    p.LastSent = now;
                    p.Retransmitted = true;
                    SendRaw(peer, p.Datagram, p.Datagram.Length);
                }
                if (now - peer.LastSent > KeepaliveSeconds)
                {
                    _sendBuf[0] = PPing;
                    SendRaw(peer, _sendBuf, 1);
                }
            }
        }

        void ReceiveAll(double now)
        {
            while (_socket != null && _socket.Available > 0)
            {
                EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                int len;
                try
                {
                    len = _socket.ReceiveFrom(_recvBuf, ref from);
                }
                catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionReset || e.SocketErrorCode == SocketError.WouldBlock)
                {
                    continue; // ICMP port unreachable from a peer that already left; the timeout handles it
                }
                if (len < 1) continue;
                try
                {
                    HandleDatagram(from, len, now);
                }
                catch (MalformedPacketException)
                {
                    // junk from the internet or a mismatched build; drop it
                }
            }
        }

        void HandleDatagram(EndPoint from, int len, double now)
        {
            byte type = _recvBuf[0];
            _byEndpoint.TryGetValue(from, out int peerId);
            _peers.TryGetValue(peerId, out var peer);
            if (peer != null && !Equals(peer.EndPoint, from)) peer = null;

            if (type == PConnectRequest)
            {
                if (!IsHost || len < 5) return;
                var r = new NetReader(_recvBuf, 1, len - 1);
                if (r.ReadUInt() != Magic) return;
                bool isNew = peer == null;
                if (isNew)
                {
                    peer = new Peer { Id = _nextId++, EndPoint = from, LastReceived = now };
                    _peers[peer.Id] = peer;
                    _byEndpoint[from] = peer.Id;
                }
                peer.LastReceived = now;
                _sendBuf[0] = PConnectAccept;
                SendRaw(peer, _sendBuf, 1);
                if (isNew) Connected?.Invoke(peer.Id);
                return;
            }

            if (type == PConnectAccept)
            {
                if (IsHost || !_connecting || !Equals(from, _connectTarget)) return;
                _connecting = false;
                peer = new Peer { Id = 0, EndPoint = from, LastReceived = now, LastSent = now };
                _peers[0] = peer;
                _byEndpoint[from] = 0;
                Connected?.Invoke(0);
                return;
            }

            if (peer == null) return;
            peer.LastReceived = now;

            switch (type)
            {
                case PUnreliable:
                    Received?.Invoke(peer.Id, Channel.Unreliable, new ArraySegment<byte>(_recvBuf, 1, len - 1));
                    break;

                case PReliable:
                {
                    if (len < ReliableHeader) return;
                    ushort seq = (ushort)(_recvBuf[1] | (_recvBuf[2] << 8));
                    _sendBuf[0] = PAck;
                    _sendBuf[1] = (byte)seq;
                    _sendBuf[2] = (byte)(seq >> 8);
                    SendRaw(peer, _sendBuf, 3); // always ack, including duplicates whose first ack was lost

                    if (seq == peer.NextExpectedSeq)
                    {
                        peer.NextExpectedSeq++;
                        Received?.Invoke(peer.Id, Channel.ReliableOrdered, new ArraySegment<byte>(_recvBuf, ReliableHeader, len - ReliableHeader));
                        while (_peers.ContainsKey(peer.Id) && peer.OutOfOrder.TryGetValue(peer.NextExpectedSeq, out var buffered))
                        {
                            peer.OutOfOrder.Remove(peer.NextExpectedSeq);
                            peer.NextExpectedSeq++;
                            Received?.Invoke(peer.Id, Channel.ReliableOrdered, new ArraySegment<byte>(buffered));
                        }
                    }
                    else if (SeqAhead(seq, peer.NextExpectedSeq) && (ushort)(seq - peer.NextExpectedSeq) < ReceiveWindow && !peer.OutOfOrder.ContainsKey(seq))
                    {
                        var copy = new byte[len - ReliableHeader];
                        Buffer.BlockCopy(_recvBuf, ReliableHeader, copy, 0, copy.Length);
                        peer.OutOfOrder[seq] = copy;
                    }
                    break;
                }

                case PAck:
                {
                    if (len < 3) return;
                    ushort seq = (ushort)(_recvBuf[1] | (_recvBuf[2] << 8));
                    if (peer.Unacked.TryGetValue(seq, out var p))
                    {
                        if (!p.Retransmitted) // Karn's rule: only sample RTT from packets sent once
                            peer.SmoothedRtt = peer.SmoothedRtt * 0.875 + (now - p.FirstSent) * 0.125;
                        peer.Unacked.Remove(seq);
                    }
                    break;
                }

                case PPing:
                    break;

                case PDisconnect:
                    RemovePeer(peer, DisconnectReason.Graceful);
                    break;
            }
        }

        static bool SeqAhead(ushort a, ushort b) => a != b && (ushort)(a - b) < 32768;

        void RemovePeer(Peer peer, DisconnectReason reason)
        {
            if (!_peers.Remove(peer.Id)) return;
            _byEndpoint.Remove(peer.EndPoint);
            Disconnected?.Invoke(peer.Id, reason);
        }

        int WriteConnectRequest(byte[] buf)
        {
            buf[0] = PConnectRequest;
            buf[1] = unchecked((byte)Magic);
            buf[2] = unchecked((byte)(Magic >> 8));
            buf[3] = unchecked((byte)(Magic >> 16));
            buf[4] = (byte)(Magic >> 24);
            return 5;
        }

        void SendRaw(Peer peer, byte[] data, int len, bool ignoreLoss = false)
        {
            peer.LastSent = Now;
            if (!ignoreLoss && SimulatedLossRate > 0 && _rng.NextDouble() < SimulatedLossRate) return;
            SendTo(peer.EndPoint, data, len);
        }

        void SendTo(EndPoint ep, byte[] data, int len)
        {
            try
            {
                _socket?.SendTo(data, 0, len, SocketFlags.None, ep);
            }
            catch (SocketException)
            {
                // full send buffer or unreachable host: reliable data gets resent, unreliable data is replaceable
            }
        }

        static Socket CreateSocket(IPEndPoint bindTo)
        {
            var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { Blocking = false };
            try
            {
                const int SIO_UDP_CONNRESET = -1744830452; // Windows reports ICMP unreachable as a recv error unless disabled
                s.IOControl(SIO_UDP_CONNRESET, new byte[] { 0 }, null);
            }
            catch (Exception)
            {
                // not Windows
            }
            s.Bind(bindTo);
            return s;
        }

        static IPAddress ResolveIPv4(string address)
        {
            if (IPAddress.TryParse(address, out var ip)) return ip;
            foreach (var a in Dns.GetHostAddresses(address))
                if (a.AddressFamily == AddressFamily.InterNetwork) return a;
            throw new ArgumentException($"no IPv4 address for '{address}'");
        }

        void EnsureStopped()
        {
            if (_socket != null) throw new InvalidOperationException("transport already running; call Shutdown first");
            _peers.Clear();
            _byEndpoint.Clear();
            _nextId = 1;
        }
    }
}
