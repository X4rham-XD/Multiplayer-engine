using System;

namespace MultiEngine.Core
{
    /// <summary>Engine-agnostic vector. The Unity/Unreal layers convert at the boundary so Core never references an engine.</summary>
    public readonly struct Vec3 : IEquatable<Vec3>
    {
        public readonly float X, Y, Z;
        public Vec3(float x, float y, float z) { X = x; Y = y; Z = z; }

        public static readonly Vec3 Zero = new Vec3(0, 0, 0);

        public static Vec3 operator +(Vec3 a, Vec3 b) => new Vec3(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        public static Vec3 operator -(Vec3 a, Vec3 b) => new Vec3(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        public static Vec3 operator *(Vec3 a, float s) => new Vec3(a.X * s, a.Y * s, a.Z * s);

        public float SqrMagnitude => X * X + Y * Y + Z * Z;

        public static Vec3 Lerp(Vec3 a, Vec3 b, float t) =>
            new Vec3(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, a.Z + (b.Z - a.Z) * t);

        public bool Equals(Vec3 o) => X == o.X && Y == o.Y && Z == o.Z;
        public override bool Equals(object obj) => obj is Vec3 v && Equals(v);
        public override int GetHashCode() => (X.GetHashCode() * 397 ^ Y.GetHashCode()) * 397 ^ Z.GetHashCode();
        public override string ToString() => $"({X:0.###}, {Y:0.###}, {Z:0.###})";
    }

    public readonly struct Quat
    {
        public readonly float X, Y, Z, W;
        public Quat(float x, float y, float z, float w) { X = x; Y = y; Z = z; W = w; }

        public static readonly Quat Identity = new Quat(0, 0, 0, 1);

        public static float Dot(Quat a, Quat b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z + a.W * b.W;

        public Quat Normalized
        {
            get
            {
                float m = (float)Math.Sqrt(X * X + Y * Y + Z * Z + W * W);
                return m < 1e-8f ? Identity : new Quat(X / m, Y / m, Z / m, W / m);
            }
        }

        /// <summary>Normalized lerp along the shortest arc. Indistinguishable from slerp at 20-60 Hz snapshot spacing and much cheaper.</summary>
        public static Quat Nlerp(Quat a, Quat b, float t)
        {
            if (Dot(a, b) < 0) b = new Quat(-b.X, -b.Y, -b.Z, -b.W);
            return new Quat(
                a.X + (b.X - a.X) * t,
                a.Y + (b.Y - a.Y) * t,
                a.Z + (b.Z - a.Z) * t,
                a.W + (b.W - a.W) * t).Normalized;
        }

        /// <summary>Angle in degrees between two rotations.</summary>
        public static float AngleBetween(Quat a, Quat b)
        {
            float d = Math.Min(Math.Abs(Dot(a.Normalized, b.Normalized)), 1f);
            return (float)(2.0 * Math.Acos(d) * 180.0 / Math.PI);
        }

        public override string ToString() => $"({X:0.###}, {Y:0.###}, {Z:0.###}, {W:0.###})";
    }

    /// <summary>
    /// Smallest-three quaternion packing into 32 bits: 2 bits for the dropped component index,
    /// 3 x 10 bits for the rest. Worst-case error is about 0.2 degrees, well under what a player can see.
    /// </summary>
    public static class QuatCompression
    {
        const float Range = 0.70710678f; // 1/sqrt(2): the three kept components always lie in [-R, R]
        const int Bits = 10;
        const int Max = (1 << Bits) - 1;

        public static uint Compress(Quat q)
        {
            q = q.Normalized;
            float[] c = { q.X, q.Y, q.Z, q.W };
            int largest = 0;
            for (int i = 1; i < 4; i++)
                if (Math.Abs(c[i]) > Math.Abs(c[largest])) largest = i;

            float sign = c[largest] < 0 ? -1f : 1f; // q and -q are the same rotation; force the dropped one positive
            uint packed = (uint)largest;
            int shift = 2;
            for (int i = 0; i < 4; i++)
            {
                if (i == largest) continue;
                float v = c[i] * sign;
                float n = (v + Range) / (2 * Range);
                uint qv = (uint)Math.Round(Clamp01(n) * Max);
                packed |= qv << shift;
                shift += Bits;
            }
            return packed;
        }

        public static Quat Decompress(uint packed)
        {
            int largest = (int)(packed & 3);
            float[] c = new float[4];
            int shift = 2;
            float sum = 0;
            for (int i = 0; i < 4; i++)
            {
                if (i == largest) continue;
                uint qv = (packed >> shift) & Max;
                float v = qv / (float)Max * (2 * Range) - Range;
                c[i] = v;
                sum += v * v;
                shift += Bits;
            }
            c[largest] = (float)Math.Sqrt(Math.Max(0f, 1f - sum));
            return new Quat(c[0], c[1], c[2], c[3]).Normalized;
        }

        static float Clamp01(float v) => v < 0 ? 0 : v > 1 ? 1 : v;
    }

    public static class Hash
    {
        /// <summary>FNV-1a 32-bit. Used to turn event names and prefab keys into stable wire ids across machines and runs.</summary>
        public static uint Fnv1a(string s)
        {
            uint h = 2166136261;
            foreach (char ch in s)
            {
                h ^= ch;
                h *= 16777619;
            }
            return h;
        }
    }
}
