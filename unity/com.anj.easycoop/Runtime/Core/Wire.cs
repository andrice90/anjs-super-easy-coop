using System;
using System.IO;
using System.Text;

namespace EasyCoop
{
    /// <summary>Writes one network message: little-endian, with bounded strings.</summary>
    public sealed class WireWriter
    {
        byte[] buffer = new byte[256];
        public int Length { get; private set; }
        public byte[] Buffer => buffer;

        public WireWriter Reset() { Length = 0; return this; }

        void Need(int n)
        {
            if (Length + n <= buffer.Length) return;
            Array.Resize(ref buffer, Math.Max(buffer.Length * 2, Length + n));
        }

        public WireWriter U8(int v) { Need(1); buffer[Length++] = (byte)v; return this; }
        public WireWriter Bool(bool v) => U8(v ? 1 : 0);
        public WireWriter U16(int v) { Need(2); buffer[Length++] = (byte)v; buffer[Length++] = (byte)(v >> 8); return this; }
        public WireWriter I32(int v) => U32((uint)v);

        public WireWriter U32(uint v)
        {
            Need(4);
            for (int i = 0; i < 4; i++) buffer[Length++] = (byte)(v >> (8 * i));
            return this;
        }

        public WireWriter F32(float v)
        {
            Need(4);
            var bytes = BitConverter.GetBytes(v);
            if (!BitConverter.IsLittleEndian) Array.Reverse(bytes);
            System.Buffer.BlockCopy(bytes, 0, buffer, Length, 4);
            Length += 4;
            return this;
        }

        public WireWriter F64(double v)
        {
            Need(8);
            long bits = BitConverter.DoubleToInt64Bits(v);
            for (int i = 0; i < 8; i++) buffer[Length++] = (byte)(bits >> (8 * i));
            return this;
        }

        public WireWriter Str(string v)
        {
            var bytes = Encoding.UTF8.GetBytes(v ?? "");
            if (bytes.Length > WireReader.MaxString) throw new ArgumentException("string too long for the wire: " + bytes.Length);
            U16(bytes.Length);
            return Raw(bytes, 0, bytes.Length);
        }

        public WireWriter Raw(byte[] data, int offset, int count)
        {
            Need(count);
            System.Buffer.BlockCopy(data, offset, buffer, Length, count);
            Length += count;
            return this;
        }

        public WireWriter Input(in CoopInput i) =>
            U8((sbyte)(i.MoveX * 127f)).U8((sbyte)(i.MoveY * 127f)).U8((sbyte)(i.AimX * 127f)).U8((sbyte)(i.AimY * 127f))
                .F32(i.LookX).F32(i.LookY).U16(i.Held).U16(i.Pressed);

        public byte[] ToArray()
        {
            var copy = new byte[Length];
            System.Buffer.BlockCopy(buffer, 0, copy, 0, Length);
            return copy;
        }
    }

    /// <summary>
    /// Reads one network message. Anything past the end throws IOException, which the session catches and treats as a
    /// malformed message, so a bad packet can't read outside itself.
    /// </summary>
    public sealed class WireReader
    {
        public const int MaxString = 16384;
        readonly byte[] data;
        readonly int end;
        int at;

        public WireReader(byte[] data, int offset, int count) { this.data = data; at = offset; end = offset + count; }
        public WireReader(byte[] data) : this(data, 0, data.Length) { }

        public int Left => end - at;

        int Take(int n)
        {
            if (n < 0 || at + n > end) throw new IOException("message cut short");
            int from = at;
            at += n;
            return from;
        }

        public int U8() => data[Take(1)];
        public bool Bool() => U8() != 0;
        public int U16() { int i = Take(2); return data[i] | data[i + 1] << 8; }
        public int I32() => (int)U32();
        public uint U32() { int i = Take(4); return (uint)(data[i] | data[i + 1] << 8 | data[i + 2] << 16 | data[i + 3] << 24); }

        public float F32()
        {
            int i = Take(4);
            if (BitConverter.IsLittleEndian) return BitConverter.ToSingle(data, i);
            return BitConverter.ToSingle(new[] { data[i + 3], data[i + 2], data[i + 1], data[i] }, 0);
        }

        public double F64()
        {
            int i = Take(8);
            long bits = 0;
            for (int k = 7; k >= 0; k--) bits = bits << 8 | data[i + k];
            return BitConverter.Int64BitsToDouble(bits);
        }

        public string Str()
        {
            int n = U16();
            if (n > MaxString) throw new IOException("string too long");
            return Encoding.UTF8.GetString(data, Take(n), n);
        }

        public byte[] Rest()
        {
            int n = Left, from = Take(n);
            var copy = new byte[n];
            System.Buffer.BlockCopy(data, from, copy, 0, n);
            return copy;
        }

        public CoopInput Input()
        {
            var i = new CoopInput
            {
                MoveX = (sbyte)U8() / 127f, MoveY = (sbyte)U8() / 127f, AimX = (sbyte)U8() / 127f, AimY = (sbyte)U8() / 127f,
                LookX = F32(), LookY = F32(), Held = (ushort)U16(), Pressed = (ushort)U16(),
            };
            if (float.IsNaN(i.LookX) || float.IsInfinity(i.LookX)) i.LookX = 0f;
            if (float.IsNaN(i.LookY) || float.IsInfinity(i.LookY)) i.LookY = 0f;
            return i;
        }
    }
}
