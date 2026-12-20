using System;
using System.Text;

namespace MultiEngine.Core
{
    /// <summary>Little-endian binary writer over a growable buffer. Reuse it with Reset() to avoid allocations per tick.</summary>
    public sealed class NetWriter
    {
        byte[] _buf;
        int _pos;

        public NetWriter(int capacity = 256) { _buf = new byte[capacity]; }

        public int Length => _pos;
        public byte[] Buffer => _buf;
        public void Reset() => _pos = 0;
        public ArraySegment<byte> Segment => new ArraySegment<byte>(_buf, 0, _pos);

        public byte[] ToArray()
        {
            var r = new byte[_pos];
            System.Buffer.BlockCopy(_buf, 0, r, 0, _pos);
            return r;
        }

        void Ensure(int extra)
        {
            if (_pos + extra <= _buf.Length) return;
            int size = _buf.Length * 2;
            while (size < _pos + extra) size *= 2;
            Array.Resize(ref _buf, size);
        }

        public void WriteByte(byte v) { Ensure(1); _buf[_pos++] = v; }
        public void WriteBool(bool v) => WriteByte(v ? (byte)1 : (byte)0);

        public void WriteUShort(ushort v)
        {
            Ensure(2);
            _buf[_pos++] = (byte)v;
            _buf[_pos++] = (byte)(v >> 8);
        }

        public void WriteUInt(uint v)
        {
            Ensure(4);
            _buf[_pos++] = (byte)v;
            _buf[_pos++] = (byte)(v >> 8);
            _buf[_pos++] = (byte)(v >> 16);
            _buf[_pos++] = (byte)(v >> 24);
        }

        public void WriteInt(int v) => WriteUInt((uint)v);

        public unsafe void WriteFloat(float v) => WriteUInt(*(uint*)&v);

        /// <summary>LEB128 varint: ids and counts are usually small, so this saves 2-3 bytes each.</summary>
        public void WriteVarUInt(uint v)
        {
            while (v >= 0x80)
            {
                WriteByte((byte)(v | 0x80));
                v >>= 7;
            }
            WriteByte((byte)v);
        }

        public void WriteString(string s)
        {
            if (s == null) { WriteVarUInt(0); return; }
            int n = Encoding.UTF8.GetByteCount(s);
            WriteVarUInt((uint)n + 1);
            Ensure(n);
            Encoding.UTF8.GetBytes(s, 0, s.Length, _buf, _pos);
            _pos += n;
        }

        public void WriteBytes(byte[] data, int offset, int count)
        {
            Ensure(count);
            System.Buffer.BlockCopy(data, offset, _buf, _pos, count);
            _pos += count;
        }

        public void WriteBlob(byte[] data)
        {
            if (data == null) { WriteVarUInt(0); return; }
            WriteVarUInt((uint)data.Length + 1);
            WriteBytes(data, 0, data.Length);
        }

        public void WriteVec3(Vec3 v) { WriteFloat(v.X); WriteFloat(v.Y); WriteFloat(v.Z); }
        public void WriteQuatCompressed(Quat q) => WriteUInt(QuatCompression.Compress(q));
    }

    public sealed class NetReader
    {
        readonly byte[] _buf;
        int _pos;
        readonly int _end;

        public NetReader(ArraySegment<byte> seg) : this(seg.Array, seg.Offset, seg.Count) { }
        public NetReader(byte[] buf) : this(buf, 0, buf.Length) { }
        public NetReader(byte[] buf, int offset, int count)
        {
            _buf = buf;
            _pos = offset;
            _end = offset + count;
        }

        public int Remaining => _end - _pos;

        void Need(int n)
        {
            if (_pos + n > _end) throw new MalformedPacketException($"need {n} bytes, have {_end - _pos}");
        }

        public byte ReadByte() { Need(1); return _buf[_pos++]; }
        public bool ReadBool() => ReadByte() != 0;

        public ushort ReadUShort()
        {
            Need(2);
            ushort v = (ushort)(_buf[_pos] | (_buf[_pos + 1] << 8));
            _pos += 2;
            return v;
        }

        public uint ReadUInt()
        {
            Need(4);
            uint v = (uint)(_buf[_pos] | (_buf[_pos + 1] << 8) | (_buf[_pos + 2] << 16) | (_buf[_pos + 3] << 24));
            _pos += 4;
            return v;
        }

        public int ReadInt() => (int)ReadUInt();

        public unsafe float ReadFloat()
        {
            uint u = ReadUInt();
            return *(float*)&u;
        }

        public uint ReadVarUInt()
        {
            uint result = 0;
            int shift = 0;
            while (true)
            {
                if (shift > 28) throw new MalformedPacketException("varint too long");
                byte b = ReadByte();
                result |= (uint)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) return result;
                shift += 7;
            }
        }

        public string ReadString()
        {
            uint n = ReadVarUInt();
            if (n == 0) return null;
            int len = (int)(n - 1);
            Need(len);
            string s = Encoding.UTF8.GetString(_buf, _pos, len);
            _pos += len;
            return s;
        }

        public byte[] ReadBlob()
        {
            uint n = ReadVarUInt();
            if (n == 0) return null;
            int len = (int)(n - 1);
            Need(len);
            var r = new byte[len];
            System.Buffer.BlockCopy(_buf, _pos, r, 0, len);
            _pos += len;
            return r;
        }

        public Vec3 ReadVec3() => new Vec3(ReadFloat(), ReadFloat(), ReadFloat());
        public Quat ReadQuatCompressed() => QuatCompression.Decompress(ReadUInt());
    }

    public sealed class MalformedPacketException : Exception
    {
        public MalformedPacketException(string msg) : base(msg) { }
    }
}
