using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace MultiEngine.Core
{
    public sealed class SessionConfig
    {
        /// <summary>Stable id of the game, e.g. the Steam app id. Clients for another game are rejected.</summary>
        public string GameId = "unknown";
        /// <summary>Version of the game adapter. Host and clients must match or state will drift.</summary>
        public string ContentVersion = "0";
        public string PlayerName = "Player";
        public int TickRate = 30;
        public int MaxPlayers = 4;
        /// <summary>Resend unchanged entities at least this often so late or lossy peers converge.</summary>
        public double IdleResendSeconds = 1.0;
    }

    public sealed class PlayerInfo
    {
        public byte Id;
        public string Name;
        public bool IsHost => Id == NetSession.HostPlayerId;
        public override string ToString() => $"#{Id} {Name}";
    }

    public sealed class NetEntity
    {
        public uint NetId;
        public byte OwnerId;
        public string PrefabKey;
        public bool IsLocal;
        public readonly SnapshotBuffer Buffer = new SnapshotBuffer();

        // owner-side bookkeeping
        internal EntityState Current;
        internal bool HasCurrent;
        internal EntityState LastSent;
        internal double LastSentTime = double.NegativeInfinity;

        /// <summary>Owner: the state set by the game. Remote: the newest received snapshot.</summary>
        public EntityState LatestState => IsLocal ? Current : Buffer.Latest;
    }

    public struct GameEvent
    {
        public byte SenderId;
        public uint NameHash;
        public uint TargetNetId;
        public byte[] Payload;
    }

    /// <summary>
    /// Host-authoritative co-op session over any <see cref="ITransport"/>.
    /// Host is player 0 and owns the world (enemies, doors, scripted sequences); each client owns its own player avatar.
    /// The host validates ownership and relays everything, so clients never talk to each other directly.
    /// </summary>
    public sealed class NetSession
    {
        public const byte HostPlayerId = 0;
        public const ushort ProtocolVersion = 1;

        enum Msg : byte { Hello = 1, Welcome, Reject, PlayerJoined, PlayerLeft, Spawn, Despawn, States, Event }

        readonly ITransport _t;
        readonly SessionConfig _cfg;
        readonly Stopwatch _clock = Stopwatch.StartNew();
        readonly NetWriter _w = new NetWriter(1024);
        readonly NetWriter _relay = new NetWriter(1024);
        readonly Dictionary<byte, PlayerInfo> _players = new Dictionary<byte, PlayerInfo>();
        readonly Dictionary<uint, NetEntity> _entities = new Dictionary<uint, NetEntity>();
        readonly HashSet<int> _pendingHello = new HashSet<int>();
        readonly Dictionary<int, double> _kickAt = new Dictionary<int, double>();
        readonly List<uint> _scratchIds = new List<uint>();
        readonly List<int> _scratchConns = new List<int>();
        uint _localCounter;
        uint _tick;
        double _tickAccumulator;
        bool _closing; // suppresses transport callbacks while we tear down on purpose

        public bool IsHost { get; private set; }
        public bool IsActive { get; private set; }
        public byte LocalPlayerId { get; private set; }
#if NET35
        // .NET 3.5 (Unity 4-era Mono) has no IReadOnlyDictionary; callers only read these.
        public Dictionary<byte, PlayerInfo> Players => _players;
        public Dictionary<uint, NetEntity> Entities => _entities;
#else
        public IReadOnlyDictionary<byte, PlayerInfo> Players => _players;
        public IReadOnlyDictionary<uint, NetEntity> Entities => _entities;
#endif
        public double Time => _clock.Elapsed.TotalSeconds;
        public SessionConfig Config => _cfg;

        /// <summary>Fires on the client once the host accepted it, and on the host right after Host().</summary>
        public event Action Started;
        public event Action<string> Ended;
        public event Action<PlayerInfo> PlayerJoined;
        public event Action<PlayerInfo> PlayerLeft;
        public event Action<NetEntity> EntitySpawned;
        public event Action<NetEntity> EntityDespawned;
        public event Action<GameEvent> EventReceived;

        public NetSession(ITransport transport, SessionConfig config)
        {
            _t = transport;
            _cfg = config;
            _t.Connected += OnConnected;
            _t.Disconnected += OnDisconnected;
            _t.Received += OnReceived;
        }

        // ---------- lifecycle ----------

        public void Host(int port)
        {
            _closing = false;
            _t.StartHost(port);
            IsHost = true;
            IsActive = true;
            LocalPlayerId = HostPlayerId;
            _players[HostPlayerId] = new PlayerInfo { Id = HostPlayerId, Name = _cfg.PlayerName };
            Started?.Invoke();
        }

        public void Join(string address, int port)
        {
            _closing = false;
            _t.Connect(address, port);
            IsHost = false;
        }

        public void Leave()
        {
            bool was = IsActive || _t.IsRunning;
            _closing = true;
            _t.Shutdown();
            ResetState();
            if (was) Ended?.Invoke("left");
        }

        void ResetState()
        {
            IsActive = false;
            _players.Clear();
            _entities.Clear();
            _pendingHello.Clear();
            _kickAt.Clear();
            _localCounter = 0;
        }

        /// <summary>Call once per frame. Pumps the transport and sends owned entity states at <see cref="SessionConfig.TickRate"/>.</summary>
        public void Update(double deltaTime)
        {
            _t.Poll();
            if (!IsActive) return;

            if (IsHost && _kickAt.Count > 0)
            {
                _scratchConns.Clear();
                foreach (var kv in _kickAt) if (Time >= kv.Value) _scratchConns.Add(kv.Key);
                foreach (var c in _scratchConns) { _kickAt.Remove(c); _t.Disconnect(c); }
            }

            _tickAccumulator += deltaTime;
            double interval = 1.0 / _cfg.TickRate;
            if (_tickAccumulator < interval) return;
            _tickAccumulator %= interval;
            _tick++;
            SendOwnedStates();
        }

        // ---------- entities ----------

        /// <summary>
        /// Register an entity this machine simulates. Ids are namespaced by owner (top byte) so nobody needs
        /// a round trip to the host to allocate one.
        /// </summary>
        public NetEntity SpawnLocal(string prefabKey, in EntityState initial)
        {
            if (!IsActive) throw new InvalidOperationException("session not started");
            uint id = ((uint)LocalPlayerId << 24) | (++_localCounter & 0xFFFFFF);
            var e = new NetEntity { NetId = id, OwnerId = LocalPlayerId, PrefabKey = prefabKey, IsLocal = true, Current = initial, HasCurrent = true };
            _entities[id] = e;
            WriteSpawn(_w, e, initial);
            if (IsHost) Broadcast(Channel.ReliableOrdered, _w, except: -1);
            else _t.Send(0, Channel.ReliableOrdered, _w.Segment);
            return e;
        }

        public void SetState(uint netId, in EntityState state)
        {
            if (!_entities.TryGetValue(netId, out var e) || !e.IsLocal) return;
            e.Current = state;
            e.HasCurrent = true;
        }

        public void DespawnLocal(uint netId)
        {
            if (!_entities.TryGetValue(netId, out var e) || !e.IsLocal) return;
            _entities.Remove(netId);
            _w.Reset();
            _w.WriteByte((byte)Msg.Despawn);
            _w.WriteVarUInt(netId);
            if (IsHost) Broadcast(Channel.ReliableOrdered, _w, except: -1);
            else _t.Send(0, Channel.ReliableOrdered, _w.Segment);
        }

        /// <summary>Remote entity pose to render this frame (interpolated in the past).</summary>
        public bool TrySampleRemote(uint netId, out EntityState state)
        {
            state = default;
            return _entities.TryGetValue(netId, out var e) && !e.IsLocal && e.Buffer.TrySample(Time, out state);
        }

        // ---------- events ----------

        /// <summary>
        /// Reliable game event (door opened, item picked up, enemy killed, cutscene started).
        /// Clients send to the host, which applies and rebroadcasts; the sender does not receive its own event.
        /// </summary>
        public void SendEvent(string name, uint targetNetId = 0, byte[] payload = null)
        {
            if (!IsActive) return;
            var ev = new GameEvent { SenderId = LocalPlayerId, NameHash = Hash.Fnv1a(name), TargetNetId = targetNetId, Payload = payload };
            WriteEvent(_w, ev);
            if (IsHost) Broadcast(Channel.ReliableOrdered, _w, except: -1);
            else _t.Send(0, Channel.ReliableOrdered, _w.Segment);
        }

        // ---------- transport callbacks ----------

        void OnConnected(int conn)
        {
            if (IsHost)
            {
                _pendingHello.Add(conn);
                return;
            }
            _w.Reset();
            _w.WriteByte((byte)Msg.Hello);
            _w.WriteUShort(ProtocolVersion);
            _w.WriteString(_cfg.GameId);
            _w.WriteString(_cfg.ContentVersion);
            _w.WriteString(_cfg.PlayerName);
            _t.Send(0, Channel.ReliableOrdered, _w.Segment);
        }

        void OnDisconnected(int conn, DisconnectReason reason)
        {
            if (_closing) return;
            if (!IsHost)
            {
                bool wasActive = IsActive;
                _closing = true;
                _t.Shutdown();
                ResetState();
                Ended?.Invoke(wasActive ? $"disconnected: {reason}" : $"could not join: {reason}");
                return;
            }
            _pendingHello.Remove(conn);
            _kickAt.Remove(conn);
            if (conn > 255 || !_players.TryGetValue((byte)conn, out var p)) return;
            RemovePlayer(p);
            _w.Reset();
            _w.WriteByte((byte)Msg.PlayerLeft);
            _w.WriteByte(p.Id);
            Broadcast(Channel.ReliableOrdered, _w, except: -1);
        }

        void OnReceived(int conn, Channel ch, ArraySegment<byte> data)
        {
            var r = new NetReader(data);
            try
            {
                var msg = (Msg)r.ReadByte();
                if (IsHost) HandleHost(conn, msg, r, data);
                else HandleClient(msg, r);
            }
            catch (MalformedPacketException)
            {
                if (IsHost) Kick(conn, "malformed packet");
            }
        }

        // ---------- host ----------

        void HandleHost(int conn, Msg msg, NetReader r, ArraySegment<byte> raw)
        {
            if (_kickAt.ContainsKey(conn)) return;

            if (_pendingHello.Contains(conn))
            {
                if (msg != Msg.Hello) return;
                _pendingHello.Remove(conn);
                ushort proto = r.ReadUShort();
                string game = r.ReadString();
                string content = r.ReadString();
                string name = r.ReadString() ?? "Player";
                if (proto != ProtocolVersion) { Kick(conn, $"protocol mismatch (host {ProtocolVersion}, you {proto})"); return; }
                if (game != _cfg.GameId) { Kick(conn, $"different game (host is playing {_cfg.GameId})"); return; }
                if (content != _cfg.ContentVersion) { Kick(conn, $"mod version mismatch (host {_cfg.ContentVersion}, you {content})"); return; }
                if (_players.Count >= _cfg.MaxPlayers || conn > 255) { Kick(conn, "session full"); return; }
                AcceptPlayer((byte)conn, Sanitize(name));
                return;
            }

            if (conn > 255 || !_players.ContainsKey((byte)conn)) return;
            byte sender = (byte)conn;

            switch (msg)
            {
                case Msg.Spawn:
                {
                    var e = ReadSpawn(r, out var st);
                    if (e.OwnerId != sender || (e.NetId >> 24) != sender) { Kick(conn, "spawned an entity it does not own"); return; }
                    if (_entities.ContainsKey(e.NetId)) return;
                    _entities[e.NetId] = e;
                    e.Buffer.Seed(st);
                    EntitySpawned?.Invoke(e);
                    _relay.Reset();
                    _relay.WriteBytes(raw.Array, raw.Offset, raw.Count);
                    Broadcast(Channel.ReliableOrdered, _relay, except: conn);
                    break;
                }
                case Msg.Despawn:
                {
                    uint id = r.ReadVarUInt();
                    if (!_entities.TryGetValue(id, out var e) || e.OwnerId != sender) return;
                    _entities.Remove(id);
                    EntityDespawned?.Invoke(e);
                    _relay.Reset();
                    _relay.WriteBytes(raw.Array, raw.Offset, raw.Count);
                    Broadcast(Channel.ReliableOrdered, _relay, except: conn);
                    break;
                }
                case Msg.States:
                {
                    uint tick = r.ReadUInt();
                    byte count = r.ReadByte();
                    _relay.Reset();
                    _relay.WriteByte((byte)Msg.States);
                    _relay.WriteUInt(tick);
                    int countPos = _relay.Length;
                    _relay.WriteByte(0); // patched below; at most 255 per message
                    byte relayed = 0;
                    for (int i = 0; i < count; i++)
                    {
                        uint id = r.ReadVarUInt();
                        var st = EntityState.Read(r);
                        if (!_entities.TryGetValue(id, out var e) || e.OwnerId != sender) continue; // drop forged updates
                        e.Buffer.Add(tick / (double)_cfg.TickRate, Time, st);
                        _relay.WriteVarUInt(id);
                        st.Write(_relay);
                        relayed++;
                    }
                    if (relayed == 0) return;
                    _relay.Buffer[countPos] = relayed;
                    Broadcast(Channel.Unreliable, _relay, except: conn);
                    break;
                }
                case Msg.Event:
                {
                    var ev = ReadEvent(r);
                    ev.SenderId = sender; // never trust the claimed sender
                    EventReceived?.Invoke(ev);
                    WriteEvent(_relay, ev);
                    Broadcast(Channel.ReliableOrdered, _relay, except: conn);
                    break;
                }
            }
        }

        void AcceptPlayer(byte id, string name)
        {
            var p = new PlayerInfo { Id = id, Name = name };

            _w.Reset();
            _w.WriteByte((byte)Msg.PlayerJoined);
            _w.WriteByte(p.Id);
            _w.WriteString(p.Name);
            Broadcast(Channel.ReliableOrdered, _w, except: -1);

            _players[id] = p;

            _w.Reset();
            _w.WriteByte((byte)Msg.Welcome);
            _w.WriteByte(id);
            _w.WriteUShort((ushort)_cfg.TickRate);
            _w.WriteVarUInt((uint)_players.Count);
            foreach (var pl in _players.Values)
            {
                _w.WriteByte(pl.Id);
                _w.WriteString(pl.Name);
            }
            _t.Send(id, Channel.ReliableOrdered, _w.Segment);

            // late join: replay every live entity; reliable-ordered guarantees these land after Welcome
            foreach (var e in _entities.Values)
            {
                WriteSpawn(_w, e, e.LatestState);
                _t.Send(id, Channel.ReliableOrdered, _w.Segment);
            }

            PlayerJoined?.Invoke(p);
        }

        void Kick(int conn, string reason)
        {
            _pendingHello.Remove(conn);
            _w.Reset();
            _w.WriteByte((byte)Msg.Reject);
            _w.WriteString(reason);
            _t.Send(conn, Channel.ReliableOrdered, _w.Segment);
            _kickAt[conn] = Time + 0.5; // give the reject time to arrive before closing
        }

        // ---------- client ----------

        void HandleClient(Msg msg, NetReader r)
        {
            switch (msg)
            {
                case Msg.Welcome:
                {
                    LocalPlayerId = r.ReadByte();
                    _cfg.TickRate = r.ReadUShort();
                    uint n = r.ReadVarUInt();
                    for (uint i = 0; i < n; i++)
                    {
                        var p = new PlayerInfo { Id = r.ReadByte(), Name = r.ReadString() };
                        _players[p.Id] = p;
                    }
                    IsActive = true;
                    Started?.Invoke();
                    foreach (var p in _players.Values) if (p.Id != LocalPlayerId) PlayerJoined?.Invoke(p);
                    break;
                }
                case Msg.Reject:
                {
                    string reason = r.ReadString();
                    _closing = true;
                    _t.Shutdown();
                    ResetState();
                    Ended?.Invoke($"rejected: {reason}");
                    break;
                }
                case Msg.PlayerJoined:
                {
                    if (!IsActive) return;
                    var p = new PlayerInfo { Id = r.ReadByte(), Name = r.ReadString() };
                    _players[p.Id] = p;
                    PlayerJoined?.Invoke(p);
                    break;
                }
                case Msg.PlayerLeft:
                {
                    byte id = r.ReadByte();
                    if (_players.TryGetValue(id, out var p)) RemovePlayer(p);
                    break;
                }
                case Msg.Spawn:
                {
                    if (!IsActive) return;
                    var e = ReadSpawn(r, out var st);
                    if (_entities.ContainsKey(e.NetId)) return;
                    _entities[e.NetId] = e;
                    e.Buffer.Seed(st);
                    EntitySpawned?.Invoke(e);
                    break;
                }
                case Msg.Despawn:
                {
                    uint id = r.ReadVarUInt();
                    if (_entities.TryGetValue(id, out var e) && !e.IsLocal)
                    {
                        _entities.Remove(id);
                        EntityDespawned?.Invoke(e);
                    }
                    break;
                }
                case Msg.States:
                {
                    if (!IsActive) return;
                    uint tick = r.ReadUInt();
                    byte count = r.ReadByte();
                    for (int i = 0; i < count; i++)
                    {
                        uint id = r.ReadVarUInt();
                        var st = EntityState.Read(r);
                        if (_entities.TryGetValue(id, out var e) && !e.IsLocal)
                            e.Buffer.Add(tick / (double)_cfg.TickRate, Time, st);
                    }
                    break;
                }
                case Msg.Event:
                    if (IsActive) EventReceived?.Invoke(ReadEvent(r));
                    break;
            }
        }

        // ---------- shared ----------

        void RemovePlayer(PlayerInfo p)
        {
            _players.Remove(p.Id);
            _scratchIds.Clear();
            foreach (var e in _entities.Values) if (e.OwnerId == p.Id) _scratchIds.Add(e.NetId);
            foreach (var id in _scratchIds)
            {
                var e = _entities[id];
                _entities.Remove(id);
                EntityDespawned?.Invoke(e);
            }
            PlayerLeft?.Invoke(p);
        }

        void SendOwnedStates()
        {
            double now = Time;
            int limit = _t.MaxPayload - 64;
            _w.Reset();
            int countPos = 0;
            byte count = 0;

            foreach (var e in _entities.Values)
            {
                if (!e.IsLocal || !e.HasCurrent) continue;
                bool changed = EntityState.DiffersVisibly(e.Current, e.LastSent);
                if (!changed && now - e.LastSentTime < _cfg.IdleResendSeconds) continue;

                if (count == 0)
                {
                    _w.Reset();
                    _w.WriteByte((byte)Msg.States);
                    _w.WriteUInt(_tick);
                    countPos = _w.Length;
                    _w.WriteByte(0);
                }
                int before = _w.Length;
                _w.WriteVarUInt(e.NetId);
                e.Current.Write(_w);
                if (_w.Length > limit && count > 0)
                {
                    // flush what fits, then restart the batch with this entity
                    int entityLen = _w.Length - before;
                    var entityBytes = new byte[entityLen];
                    Buffer.BlockCopy(_w.Buffer, before, entityBytes, 0, entityLen);
                    _w.Buffer[countPos] = count;
                    var full = new ArraySegment<byte>(_w.Buffer, 0, before);
                    SendStates(full);
                    _w.Reset();
                    _w.WriteByte((byte)Msg.States);
                    _w.WriteUInt(_tick);
                    countPos = _w.Length;
                    _w.WriteByte(0);
                    _w.WriteBytes(entityBytes, 0, entityLen);
                    count = 0;
                }
                count++;
                e.LastSent = e.Current;
                e.LastSentTime = now;
                if (count == 255)
                {
                    _w.Buffer[countPos] = count;
                    SendStates(_w.Segment);
                    count = 0;
                }
            }
            if (count > 0)
            {
                _w.Buffer[countPos] = count;
                SendStates(_w.Segment);
            }
        }

        void SendStates(ArraySegment<byte> seg)
        {
            if (IsHost)
            {
                foreach (var p in _players.Keys)
                    if (p != HostPlayerId) _t.Send(p, Channel.Unreliable, seg);
            }
            else _t.Send(0, Channel.Unreliable, seg);
        }

        void Broadcast(Channel ch, NetWriter w, int except)
        {
            foreach (var p in _players.Keys)
                if (p != HostPlayerId && p != except) _t.Send(p, ch, w.Segment);
        }

        static void WriteSpawn(NetWriter w, NetEntity e, in EntityState st)
        {
            w.Reset();
            w.WriteByte((byte)Msg.Spawn);
            w.WriteVarUInt(e.NetId);
            w.WriteByte(e.OwnerId);
            w.WriteString(e.PrefabKey);
            st.Write(w);
        }

        static NetEntity ReadSpawn(NetReader r, out EntityState st)
        {
            var e = new NetEntity { NetId = r.ReadVarUInt(), OwnerId = r.ReadByte(), PrefabKey = r.ReadString(), IsLocal = false };
            st = EntityState.Read(r);
            return e;
        }

        static void WriteEvent(NetWriter w, in GameEvent ev)
        {
            w.Reset();
            w.WriteByte((byte)Msg.Event);
            w.WriteByte(ev.SenderId);
            w.WriteUInt(ev.NameHash);
            w.WriteVarUInt(ev.TargetNetId);
            w.WriteBlob(ev.Payload);
        }

        static GameEvent ReadEvent(NetReader r) => new GameEvent
        {
            SenderId = r.ReadByte(),
            NameHash = r.ReadUInt(),
            TargetNetId = r.ReadVarUInt(),
            Payload = r.ReadBlob(),
        };

        static string Sanitize(string name)
        {
            name = name.Trim();
            if (name.Length == 0) name = "Player";
            return name.Length > 24 ? name.Substring(0, 24) : name;
        }
    }
}
