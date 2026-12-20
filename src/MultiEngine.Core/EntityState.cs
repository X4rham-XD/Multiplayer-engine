using System;
using System.Collections.Generic;

namespace MultiEngine.Core
{
    public struct AnimParam
    {
        public int Hash; // Animator.StringToHash on Unity; any stable int elsewhere
        public float Value; // bools and triggers are sent as 0/1
        public AnimParam(int hash, float value) { Hash = hash; Value = value; }
    }

    /// <summary>One replicated snapshot of an entity: transform plus optional velocity and animator state.</summary>
    public struct EntityState
    {
        public Vec3 Position;
        public Quat Rotation;
        public Vec3 Velocity;
        public bool HasVelocity;
        public bool HasAnim;
        public int AnimStateHash;
        public float AnimNormalizedTime;
        public AnimParam[] AnimParams;

        const byte FVel = 1, FAnim = 2;

        public void Write(NetWriter w)
        {
            byte flags = 0;
            if (HasVelocity) flags |= FVel;
            if (HasAnim) flags |= FAnim;
            w.WriteByte(flags);
            w.WriteVec3(Position);
            w.WriteQuatCompressed(Rotation);
            if (HasVelocity) w.WriteVec3(Velocity);
            if (HasAnim)
            {
                w.WriteInt(AnimStateHash);
                w.WriteFloat(AnimNormalizedTime);
                int n = AnimParams?.Length ?? 0;
                w.WriteVarUInt((uint)n);
                for (int i = 0; i < n; i++)
                {
                    w.WriteInt(AnimParams[i].Hash);
                    w.WriteFloat(AnimParams[i].Value);
                }
            }
        }

        public static EntityState Read(NetReader r)
        {
            var s = new EntityState();
            byte flags = r.ReadByte();
            s.Position = r.ReadVec3();
            s.Rotation = r.ReadQuatCompressed();
            if ((flags & FVel) != 0) { s.HasVelocity = true; s.Velocity = r.ReadVec3(); }
            if ((flags & FAnim) != 0)
            {
                s.HasAnim = true;
                s.AnimStateHash = r.ReadInt();
                s.AnimNormalizedTime = r.ReadFloat();
                uint n = r.ReadVarUInt();
                if (n > 256) throw new MalformedPacketException("too many anim params");
                s.AnimParams = new AnimParam[n];
                for (int i = 0; i < n; i++) s.AnimParams[i] = new AnimParam(r.ReadInt(), r.ReadFloat());
            }
            return s;
        }

        /// <summary>True when the difference would be visible on the other end; unchanged entities are not resent every tick.</summary>
        public static bool DiffersVisibly(in EntityState a, in EntityState b)
        {
            if ((a.Position - b.Position).SqrMagnitude > 1e-6f) return true; // 1 mm
            if (Quat.AngleBetween(a.Rotation, b.Rotation) > 0.25f) return true;
            if (a.HasAnim != b.HasAnim || a.AnimStateHash != b.AnimStateHash) return true;
            if (a.HasAnim)
            {
                int na = a.AnimParams?.Length ?? 0, nb = b.AnimParams?.Length ?? 0;
                if (na != nb) return true;
                for (int i = 0; i < na; i++)
                    if (a.AnimParams[i].Hash != b.AnimParams[i].Hash || Math.Abs(a.AnimParams[i].Value - b.AnimParams[i].Value) > 1e-3f)
                        return true;
            }
            return false;
        }

        public static EntityState Interpolate(in EntityState a, in EntityState b, float t)
        {
            var s = b; // discrete data (anim state, params) snaps to the newer snapshot
            s.Position = Vec3.Lerp(a.Position, b.Position, t);
            s.Rotation = Quat.Nlerp(a.Rotation, b.Rotation, t);
            if (a.HasVelocity && b.HasVelocity) s.Velocity = Vec3.Lerp(a.Velocity, b.Velocity, t);
            if (a.HasAnim && b.HasAnim && a.AnimStateHash == b.AnimStateHash)
                s.AnimNormalizedTime = a.AnimNormalizedTime + (b.AnimNormalizedTime - a.AnimNormalizedTime) * t;
            return s;
        }
    }

    /// <summary>
    /// Buffers snapshots from the owner and plays them back slightly in the past so remote players move smoothly
    /// despite jitter and loss. Times are in the sender's clock; the buffer learns the clock offset itself.
    /// </summary>
    public sealed class SnapshotBuffer
    {
        struct Snap { public double Time; public EntityState State; }

        readonly List<Snap> _snaps = new List<Snap>(16);
        double _offset; // remoteTime - localTime, smoothed
        bool _hasOffset;

        /// <summary>Playback delay. 100 ms covers three 30 Hz ticks, enough to ride out one or two lost snapshots.</summary>
        public double InterpolationDelay = 0.1;
        /// <summary>How far past the newest snapshot to extrapolate with velocity before freezing.</summary>
        public double MaxExtrapolation = 0.25;

        EntityState _seed;
        bool _hasSeed;

        public int Count => _snaps.Count;

        /// <summary>State from the spawn message; shown until the first timed snapshot arrives.</summary>
        public void Seed(in EntityState state) { _seed = state; _hasSeed = true; }

        public void Add(double remoteTime, double localNow, in EntityState state)
        {
            double sample = remoteTime - localNow;
            if (!_hasOffset) { _offset = sample; _hasOffset = true; }
            else _offset += (sample - _offset) * 0.05;

            int i = _snaps.Count;
            while (i > 0 && _snaps[i - 1].Time > remoteTime) i--;
            if (i > 0 && _snaps[i - 1].Time == remoteTime) return; // duplicate
            _snaps.Insert(i, new Snap { Time = remoteTime, State = state });
            if (_snaps.Count > 32) _snaps.RemoveAt(0);
        }

        public bool TrySample(double localNow, out EntityState state)
        {
            state = default;
            if (_snaps.Count == 0)
            {
                state = _seed;
                return _hasSeed;
            }
            double t = localNow + _offset - InterpolationDelay;

            if (t <= _snaps[0].Time) { state = _snaps[0].State; return true; }

            for (int i = 0; i < _snaps.Count - 1; i++)
            {
                var a = _snaps[i];
                var b = _snaps[i + 1];
                if (t >= a.Time && t <= b.Time)
                {
                    float f = (float)((t - a.Time) / (b.Time - a.Time));
                    state = EntityState.Interpolate(a.State, b.State, f);
                    // drop snapshots we can never sample again
                    if (i > 1) _snaps.RemoveRange(0, i - 1);
                    return true;
                }
            }

            var last = _snaps[_snaps.Count - 1];
            state = last.State;
            double over = Math.Min(t - last.Time, MaxExtrapolation);
            if (last.State.HasVelocity && over > 0) state.Position = last.State.Position + last.State.Velocity * (float)over;
            return true;
        }

        public EntityState Latest => _snaps.Count == 0 ? _seed : _snaps[_snaps.Count - 1].State;
    }
}
