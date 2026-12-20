using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using MultiEngine.Core;
using MultiEngine.Steam;
using Xunit;

namespace MultiEngine.Core.Tests
{
    /// <summary>In-memory stand-in for Steam's relay network: SteamIDs find each other, messages queue until Poll.</summary>
    sealed class FakeSteamNet
    {
        public readonly Dictionary<ulong, FakeLayer> Listeners = new Dictionary<ulong, FakeLayer>();
        uint _nextHandle = 100;
        public uint NewHandle() => _nextHandle++;
    }

    sealed class FakeLayer : ISteamSocketLayer
    {
        readonly FakeSteamNet _net;
        readonly Queue<Action> _inbox = new Queue<Action>();
        readonly Dictionary<uint, (FakeLayer peer, uint peerHandle)> _links = new Dictionary<uint, (FakeLayer, uint)>();
        public int ReliableSends, UnreliableSends;

        public FakeLayer(FakeSteamNet net, ulong id) { _net = net; LocalSteamId = id; }
        public ulong LocalSteamId { get; }
        public event Action<uint, ulong> PeerConnected;
        public event Action<uint, bool> PeerDisconnected;
        public event Action<uint, byte[], int> MessageReceived;

        public void Listen() => _net.Listeners[LocalSteamId] = this;

        public void Connect(ulong hostSteamId)
        {
            uint mine = _net.NewHandle();
            if (!_net.Listeners.TryGetValue(hostSteamId, out var host))
            {
                _inbox.Enqueue(() => PeerDisconnected?.Invoke(mine, false));
                return;
            }
            uint theirs = _net.NewHandle();
            _links[mine] = (host, theirs);
            host._links[theirs] = (this, mine);
            host._inbox.Enqueue(() => host.PeerConnected?.Invoke(theirs, LocalSteamId));
            _inbox.Enqueue(() => PeerConnected?.Invoke(mine, hostSteamId));
        }

        public bool Send(uint handle, byte[] data, int offset, int count, bool reliable)
        {
            if (!_links.TryGetValue(handle, out var l)) return false;
            if (reliable) ReliableSends++; else UnreliableSends++;
            var copy = new byte[count];
            Buffer.BlockCopy(data, offset, copy, 0, count);
            l.peer._inbox.Enqueue(() => l.peer.MessageReceived?.Invoke(l.peerHandle, copy, count));
            return true;
        }

        public void Close(uint handle)
        {
            if (!_links.TryGetValue(handle, out var l)) return;
            _links.Remove(handle);
            l.peer._links.Remove(l.peerHandle);
            l.peer._inbox.Enqueue(() => l.peer.PeerDisconnected?.Invoke(l.peerHandle, false));
        }

        /// <summary>Simulate the remote game crashing: the other side sees a timeout.</summary>
        public void Vanish()
        {
            foreach (var kv in _links.ToList())
            {
                var l = kv.Value;
                l.peer._links.Remove(l.peerHandle);
                l.peer._inbox.Enqueue(() => l.peer.PeerDisconnected?.Invoke(l.peerHandle, true));
            }
            _links.Clear();
            _inbox.Clear();
        }

        public void Poll() { while (_inbox.Count > 0) _inbox.Dequeue()(); }
        public void Shutdown() { foreach (var h in _links.Keys.ToList()) Close(h); _net.Listeners.Remove(LocalSteamId); }
        public void Dispose() => Shutdown();
    }

    public class SteamTransportTests
    {
        const ulong HostId = 76561198000000001, AliceId = 76561198000000002, BobId = 76561198000000003;

        sealed class Node
        {
            public FakeLayer L;
            public SteamTransport T;
            public NetSession S;
            public readonly List<string> Log = new List<string>();
            public readonly List<GameEvent> Events = new List<GameEvent>();
            public string EndReason;

            public Node(FakeSteamNet net, ulong id, string name)
            {
                L = new FakeLayer(net, id);
                T = new SteamTransport(L);
                S = new NetSession(T, new SessionConfig { GameId = "unity:The Gassal", ContentVersion = "0.2.0", PlayerName = name });
                S.PlayerJoined += p => Log.Add("join " + p.Name);
                S.PlayerLeft += p => Log.Add("left " + p.Name);
                S.EventReceived += e => Events.Add(e);
                S.Ended += r => EndReason = r;
            }
        }

        static void Run(Func<bool> done, params Node[] nodes)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!done())
            {
                foreach (var n in nodes) n.S.Update(1.0 / 60);
                if (DateTime.UtcNow > deadline) throw new TimeoutException();
                Thread.Sleep(1);
            }
        }

        [Fact]
        public void PlayersJoinBySteamIdAndShareEventsAndPoses()
        {
            var net = new FakeSteamNet();
            var host = new Node(net, HostId, "Host");
            var alice = new Node(net, AliceId, "Alice");
            var bob = new Node(net, BobId, "Bob");
            host.S.Host(0);
            alice.S.Join(HostId.ToString(), 0);
            bob.S.Join(HostId.ToString(), 0);
            Run(() => alice.S.IsActive && bob.S.IsActive && alice.S.Players.Count == 3 && bob.S.Players.Count == 3, host, alice, bob);

            var avatar = alice.S.SpawnLocal("player", new EntityState { Position = new Vec3(4, 1, 2), Rotation = Quat.Identity });
            Run(() => bob.S.Entities.ContainsKey(avatar.NetId) && host.S.Entities.ContainsKey(avatar.NetId), host, alice, bob);

            alice.S.SendEvent("uhfps.door", 0, new byte[] { 1, 2, 3 });
            Run(() => bob.Events.Count == 1 && host.Events.Count == 1, host, alice, bob);
            Assert.Equal(Hash.Fnv1a("uhfps.door"), bob.Events[0].NameHash);
            Assert.Equal(new byte[] { 1, 2, 3 }, bob.Events[0].Payload);
            Assert.Empty(alice.Events); // the sender does not get its own event back

            Assert.True(alice.L.UnreliableSends > 0, "snapshots should use Steam's unreliable send");
            Assert.True(alice.L.ReliableSends > 0, "joins and events should use Steam's reliable send");
        }

        [Fact]
        public void ConnectingToAbsentHostFails()
        {
            var net = new FakeSteamNet();
            var alice = new Node(net, AliceId, "Alice");
            alice.S.Join(HostId.ToString(), 0);
            Run(() => alice.EndReason != null, alice);
            Assert.False(alice.S.IsActive);
        }

        [Fact]
        public void HostSeesCrashedClientLeave()
        {
            var net = new FakeSteamNet();
            var host = new Node(net, HostId, "Host");
            var alice = new Node(net, AliceId, "Alice");
            host.S.Host(0);
            alice.S.Join(HostId.ToString(), 0);
            Run(() => host.S.Players.Count == 2, host, alice);

            alice.L.Vanish();
            Run(() => host.Log.Contains("left Alice"), host);
            Assert.Single(host.S.Players);
        }

        [Fact]
        public void ClientEndsWhenHostLeaves()
        {
            var net = new FakeSteamNet();
            var host = new Node(net, HostId, "Host");
            var alice = new Node(net, AliceId, "Alice");
            host.S.Host(0);
            alice.S.Join(HostId.ToString(), 0);
            Run(() => alice.S.IsActive, host, alice);

            host.S.Leave();
            Run(() => alice.EndReason != null, alice);
            Assert.False(alice.S.IsActive);
        }

        [Fact]
        public void RejectsNonSteamIdAddress()
        {
            var t = new SteamTransport(new FakeLayer(new FakeSteamNet(), AliceId));
            Assert.Throws<ArgumentException>(() => t.Connect("127.0.0.1", 27560));
        }

        [Fact]
        public void ParsesConnectLobbyFromSteamLaunchArgs()
        {
            Assert.Equal(109775241000000123UL, SteamPlatform.LobbyFromCommandLine(new[] { "The Gassal.exe", "+connect_lobby", "109775241000000123" }));
            Assert.Equal(0UL, SteamPlatform.LobbyFromCommandLine(new[] { "The Gassal.exe" }));
        }
    }
}
