using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using MultiEngine.Core;
using Xunit;

namespace MultiEngine.Core.Tests
{
    public class SerializationTests
    {
        [Fact]
        public void PrimitivesRoundTrip()
        {
            var w = new NetWriter(4);
            w.WriteByte(7);
            w.WriteUShort(65000);
            w.WriteInt(-123456);
            w.WriteFloat(3.25f);
            w.WriteVarUInt(300);
            w.WriteVarUInt(uint.MaxValue);
            w.WriteString("héllo");
            w.WriteString(null);
            w.WriteBlob(new byte[] { 1, 2, 3 });
            w.WriteVec3(new Vec3(1, -2, 3.5f));

            var r = new NetReader(w.ToArray());
            Assert.Equal(7, r.ReadByte());
            Assert.Equal(65000, r.ReadUShort());
            Assert.Equal(-123456, r.ReadInt());
            Assert.Equal(3.25f, r.ReadFloat());
            Assert.Equal(300u, r.ReadVarUInt());
            Assert.Equal(uint.MaxValue, r.ReadVarUInt());
            Assert.Equal("héllo", r.ReadString());
            Assert.Null(r.ReadString());
            Assert.Equal(new byte[] { 1, 2, 3 }, r.ReadBlob());
            Assert.Equal(new Vec3(1, -2, 3.5f), r.ReadVec3());
            Assert.Equal(0, r.Remaining);
        }

        [Fact]
        public void TruncatedPacketThrowsMalformed()
        {
            var r = new NetReader(new byte[] { 1, 2 });
            Assert.Throws<MalformedPacketException>(() => r.ReadUInt());
        }

        [Fact]
        public void QuaternionCompressionErrorUnderHalfDegree()
        {
            var rng = new Random(42);
            float worst = 0;
            for (int i = 0; i < 20000; i++)
            {
                var q = new Quat((float)(rng.NextDouble() * 2 - 1), (float)(rng.NextDouble() * 2 - 1),
                                 (float)(rng.NextDouble() * 2 - 1), (float)(rng.NextDouble() * 2 - 1)).Normalized;
                var back = QuatCompression.Decompress(QuatCompression.Compress(q));
                worst = Math.Max(worst, Quat.AngleBetween(q, back));
            }
            Assert.True(worst < 0.5f, $"worst error {worst} deg");
        }

        [Fact]
        public void EntityStateWithAnimRoundTrips()
        {
            var s = new EntityState
            {
                Position = new Vec3(10, 0, -4),
                Rotation = Quat.Identity,
                HasVelocity = true,
                Velocity = new Vec3(1, 0, 0),
                HasAnim = true,
                AnimStateHash = 12345,
                AnimNormalizedTime = 0.5f,
                AnimParams = new[] { new AnimParam(1, 2.5f), new AnimParam(-7, 1f) },
            };
            var w = new NetWriter();
            s.Write(w);
            var back = EntityState.Read(new NetReader(w.ToArray()));
            Assert.False(EntityState.DiffersVisibly(s, back));
            Assert.Equal(s.Velocity, back.Velocity);
            Assert.Equal(2, back.AnimParams.Length);
        }
    }

    public class InterpolationTests
    {
        static EntityState At(float x) => new EntityState { Position = new Vec3(x, 0, 0), Rotation = Quat.Identity };

        [Fact]
        public void SamplesBetweenSnapshotsInThePast()
        {
            var b = new SnapshotBuffer { InterpolationDelay = 0.1 };
            // sender clock = local clock + 100 s; snapshots every 0.1 s moving 1 unit each
            for (int i = 0; i <= 10; i++) b.Add(100 + i * 0.1, i * 0.1, At(i));
            Assert.True(b.TrySample(1.0, out var s)); // render time = remote 101.0 - 0.1 = 100.9 -> x = 9
            Assert.InRange(s.Position.X, 8.9f, 9.1f);
            Assert.True(b.TrySample(0.95, out s));
            Assert.InRange(s.Position.X, 8.4f, 8.6f);
        }

        [Fact]
        public void ExtrapolatesWithVelocityThenStops()
        {
            var b = new SnapshotBuffer { InterpolationDelay = 0, MaxExtrapolation = 0.25 };
            var st = At(0);
            st.HasVelocity = true;
            st.Velocity = new Vec3(10, 0, 0);
            b.Add(0, 0, st);
            Assert.True(b.TrySample(0.1, out var s));
            Assert.InRange(s.Position.X, 0.99f, 1.01f);
            Assert.True(b.TrySample(5, out s));
            Assert.InRange(s.Position.X, 2.49f, 2.51f);
        }

        [Fact]
        public void SeedIsShownBeforeFirstSnapshot()
        {
            var b = new SnapshotBuffer();
            Assert.False(b.TrySample(0, out _));
            b.Seed(At(5));
            Assert.True(b.TrySample(0, out var s));
            Assert.Equal(5, s.Position.X);
        }
    }

    public class UdpTransportTests
    {
        static void PumpUntil(Func<bool> done, params ITransport[] ts)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!done())
            {
                foreach (var t in ts) t.Poll();
                if (DateTime.UtcNow > deadline) throw new TimeoutException();
                Thread.Sleep(1);
            }
        }

        [Fact]
        public void ReliableChannelDeliversEverythingInOrderUnder30PercentLoss()
        {
            using var host = new UdpTransport { SimulatedLossRate = 0.3 };
            using var client = new UdpTransport { SimulatedLossRate = 0.3 };
            host.StartHost(0);
            int port = host.LocalPort;

            var got = new List<int>();
            int hostConn = -1;
            bool clientUp = false;
            host.Connected += c => hostConn = c;
            client.Connected += _ => clientUp = true;
            host.Received += (c, ch, data) =>
            {
                if (ch == Channel.ReliableOrdered) got.Add(new NetReader(data).ReadInt());
            };

            client.Connect("127.0.0.1", port);
            PumpUntil(() => clientUp && hostConn > 0, host, client);

            const int N = 500;
            var w = new NetWriter();
            for (int i = 0; i < N; i++)
            {
                w.Reset();
                w.WriteInt(i);
                client.Send(0, Channel.ReliableOrdered, w.Segment);
            }
            PumpUntil(() => got.Count == N, host, client);
            Assert.Equal(Enumerable.Range(0, N), got);
        }

        [Fact]
        public void ConnectToNobodyFailsWithConnectFailed()
        {
            using var client = new UdpTransport { TimeoutSeconds = 0.5 };
            DisconnectReason? reason = null;
            client.Disconnected += (_, r) => reason = r;
            client.Connect("127.0.0.1", 1); // nothing listens on port 1
            PumpUntil(() => reason != null, client);
            Assert.Equal(DisconnectReason.ConnectFailed, reason);
        }

        [Fact]
        public void PeerTimesOutWhenRemoteVanishes()
        {
            using var host = new UdpTransport { TimeoutSeconds = 0.5 };
            using var client = new UdpTransport();
            host.StartHost(0);
            int conn = -1;
            DisconnectReason? reason = null;
            host.Connected += c => conn = c;
            host.Disconnected += (_, r) => reason = r;
            bool up = false;
            client.Connected += _ => up = true;
            client.Connect("127.0.0.1", host.LocalPort);
            PumpUntil(() => up && conn > 0, host, client);

            // the client goes silent without a goodbye, like a crashed game or pulled cable
            client.SimulatedLossRate = 1.0;

            PumpUntil(() => reason != null, host);
            Assert.Equal(DisconnectReason.Timeout, reason);
        }
    }

    public class SessionTests
    {
        sealed class Node
        {
            public UdpTransport T;
            public NetSession S;
            public readonly List<string> Log = new List<string>();
            public readonly List<GameEvent> Events = new List<GameEvent>();
            public string EndReason;

            public Node(string name, string game = "steam:12345", string version = "1.0")
            {
                T = new UdpTransport();
                S = new NetSession(T, new SessionConfig { GameId = game, ContentVersion = version, PlayerName = name, TickRate = 30 });
                S.PlayerJoined += p => Log.Add($"join {p.Name}");
                S.PlayerLeft += p => Log.Add($"left {p.Name}");
                S.EntitySpawned += e => Log.Add($"spawn {e.PrefabKey}");
                S.EntityDespawned += e => Log.Add($"despawn {e.PrefabKey}");
                S.EventReceived += ev => Events.Add(ev);
                S.Ended += r => EndReason = r;
            }
        }

        static void Run(Func<bool> done, params Node[] nodes)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            var last = DateTime.UtcNow;
            while (!done())
            {
                var now = DateTime.UtcNow;
                double dt = (now - last).TotalSeconds;
                last = now;
                foreach (var n in nodes) n.S.Update(dt);
                if (now > deadline) throw new TimeoutException();
                Thread.Sleep(2);
            }
        }

        static EntityState Pose(float x) => new EntityState { Position = new Vec3(x, 1, 0), Rotation = Quat.Identity };

        [Fact]
        public void ThreePlayersSeeEachOtherMoveAndShareEvents()
        {
            var host = new Node("Host");
            var a = new Node("Alice");
            var b = new Node("Bob");
            try
            {
                host.S.Host(0);
                int port = host.T.LocalPort;

                // host owns an enemy before anyone joins: late joiners must still get it
                var enemy = host.S.SpawnLocal("enemy/stalker", Pose(-5));

                a.S.Join("127.0.0.1", port);
                Run(() => a.S.IsActive, host, a);
                b.S.Join("127.0.0.1", port);
                Run(() => b.S.IsActive && a.S.Players.Count == 3, host, a, b);

                Assert.Equal(3, host.S.Players.Count);
                Assert.Contains("join Bob", a.Log);
                Assert.Contains("spawn enemy/stalker", b.Log); // late join replay

                var aliceAvatar = a.S.SpawnLocal("player", Pose(0));
                Run(() => b.S.Entities.ContainsKey(aliceAvatar.NetId) && host.S.Entities.ContainsKey(aliceAvatar.NetId), host, a, b);

                // Alice walks to x=10; Bob must see her get there via host relay
                for (int step = 0; step <= 20; step++)
                {
                    a.S.SetState(aliceAvatar.NetId, Pose(step * 0.5f));
                    var until = DateTime.UtcNow.AddMilliseconds(20);
                    Run(() => DateTime.UtcNow >= until, host, a, b);
                }
                Run(() => b.S.TrySampleRemote(aliceAvatar.NetId, out var s) && Math.Abs(s.Position.X - 10) < 0.01f, host, a, b);

                // the enemy moves on the host; both clients see it
                host.S.SetState(enemy.NetId, Pose(3));
                Run(() => a.S.TrySampleRemote(enemy.NetId, out var s1) && Math.Abs(s1.Position.X - 3) < 0.01f
                       && b.S.TrySampleRemote(enemy.NetId, out var s2) && Math.Abs(s2.Position.X - 3) < 0.01f, host, a, b);

                // Bob opens a door; host and Alice hear it with Bob as the verified sender
                b.S.SendEvent("door.open", 42, Encoding.UTF8.GetBytes("cellar"));
                Run(() => host.Events.Count == 1 && a.Events.Count == 1, host, a, b);
                Assert.Equal(Hash.Fnv1a("door.open"), a.Events[0].NameHash);
                Assert.Equal(b.S.LocalPlayerId, a.Events[0].SenderId);
                Assert.Equal(42u, a.Events[0].TargetNetId);
                Assert.Equal("cellar", Encoding.UTF8.GetString(a.Events[0].Payload));
                Assert.Empty(b.Events); // sender does not get an echo

                // Alice quits: her avatar disappears for everyone
                a.S.Leave();
                Run(() => b.Log.Contains("left Alice") && !b.S.Entities.ContainsKey(aliceAvatar.NetId), host, b);
                Assert.Equal(2, host.S.Players.Count);
            }
            finally
            {
                host.S.Leave();
                a.S.Leave();
                b.S.Leave();
            }
        }

        [Fact]
        public void MismatchedModVersionIsRejectedWithReason()
        {
            var host = new Node("Host", version: "1.0");
            var c = new Node("Old", version: "0.9");
            try
            {
                host.S.Host(0);
                c.S.Join("127.0.0.1", host.T.LocalPort);
                Run(() => c.EndReason != null, host, c);
                Assert.Contains("mod version mismatch", c.EndReason);
                Assert.False(c.S.IsActive);
                Assert.Single(host.S.Players);
            }
            finally
            {
                host.S.Leave();
                c.S.Leave();
            }
        }

        [Fact]
        public void DifferentGameIsRejected()
        {
            var host = new Node("Host", game: "steam:1");
            var c = new Node("Other", game: "steam:2");
            try
            {
                host.S.Host(0);
                c.S.Join("127.0.0.1", host.T.LocalPort);
                Run(() => c.EndReason != null, host, c);
                Assert.Contains("different game", c.EndReason);
            }
            finally
            {
                host.S.Leave();
                c.S.Leave();
            }
        }

        [Fact]
        public void ManyEntitiesAreSplitAcrossPackets()
        {
            var host = new Node("Host");
            var c = new Node("C");
            try
            {
                host.S.Host(0);
                c.S.Join("127.0.0.1", host.T.LocalPort);
                Run(() => c.S.IsActive, host, c);
                var ids = new List<uint>();
                for (int i = 0; i < 300; i++) ids.Add(host.S.SpawnLocal("prop", Pose(i)).NetId);
                foreach (var id in ids) host.S.SetState(id, Pose(1000));
                Run(() => ids.All(id => c.S.Entities.TryGetValue(id, out var e) && Math.Abs(e.LatestState.Position.X - 1000) < 0.01f), host, c);
            }
            finally
            {
                host.S.Leave();
                c.S.Leave();
            }
        }
    }
}
