using System;
using System.IO;
using System.Text;

namespace ZAN
{
    /// <summary>Packs values into a small byte array. Read them back in the same order with <see cref="ZanReader"/>.</summary>
    public sealed class ZanWriter
    {
        private byte[] buffer;
        public int Length { get; private set; }

        public ZanWriter(int capacity = 64) { buffer = new byte[Math.Max(capacity, 8)]; }

        private int Take(int count)
        {
            if (Length + count > buffer.Length) Array.Resize(ref buffer, Math.Max(buffer.Length * 2, Length + count));
            int at = Length;
            Length += count;
            return at;
        }

        public ZanWriter Byte(byte value) { int at = Take(1); buffer[at] = value; return this; }
        public ZanWriter Bool(bool value) => Byte(value ? (byte)1 : (byte)0);
        public ZanWriter UShort(ushort value) { int at = Take(2); buffer[at] = (byte)value; buffer[at + 1] = (byte)(value >> 8); return this; }
        public ZanWriter Short(short value) => UShort((ushort)value);
        public ZanWriter UInt(uint value) { int at = Take(4); for (int i = 0; i < 4; i++) buffer[at + i] = (byte)(value >> (8 * i)); return this; }
        public ZanWriter Int(int value) => UInt((uint)value);
        public ZanWriter ULong(ulong value) { int at = Take(8); for (int i = 0; i < 8; i++) buffer[at + i] = (byte)(value >> (8 * i)); return this; }
        public ZanWriter Long(long value) => ULong((ulong)value);
        public ZanWriter Double(double value) => Long(BitConverter.DoubleToInt64Bits(value));

        public ZanWriter Float(float value)
        {
            byte[] raw = BitConverter.GetBytes(value);
            if (!BitConverter.IsLittleEndian) Array.Reverse(raw);
            return Raw(raw, 0, 4);
        }

        /// <summary>A whole number that takes one byte below 128, two below 16384, and so on.</summary>
        public ZanWriter Packed(uint value)
        {
            while (value >= 0x80) { Byte((byte)(value | 0x80)); value >>= 7; }
            return Byte((byte)value);
        }

        /// <summary>Text, or null.</summary>
        public ZanWriter String(string value) => Bytes(value == null ? null : Encoding.UTF8.GetBytes(value));

        /// <summary>A byte array with its length, or null.</summary>
        public ZanWriter Bytes(byte[] value)
        {
            if (value == null) return Packed(0);
            Packed((uint)value.Length + 1);
            return Raw(value, 0, value.Length);
        }

        /// <summary>Bytes without a length in front.</summary>
        public ZanWriter Raw(byte[] value, int offset, int count) { int at = Take(count); Buffer.BlockCopy(value, offset, buffer, at, count); return this; }

        public byte[] ToArray() { var result = new byte[Length]; Buffer.BlockCopy(buffer, 0, result, 0, Length); return result; }
    }

    /// <summary>Reads what <see cref="ZanWriter"/> wrote. Throws <see cref="InvalidDataException"/> when the data is too short.</summary>
    public sealed class ZanReader
    {
        private readonly byte[] buffer;
        private readonly int end;
        private int position;

        public ZanReader(byte[] data) : this(data, 0, data.Length) { }
        public ZanReader(byte[] data, int offset, int count) { buffer = data; position = offset; end = offset + count; }

        public int Remaining => end - position;

        private int Take(int count)
        {
            if (count < 0 || count > Remaining) throw new InvalidDataException("The message is shorter than expected.");
            int at = position;
            position += count;
            return at;
        }

        public byte Byte() => buffer[Take(1)];
        public bool Bool() => Byte() != 0;
        public ushort UShort() { int at = Take(2); return (ushort)(buffer[at] | buffer[at + 1] << 8); }
        public short Short() => (short)UShort();
        public uint UInt() { int at = Take(4); uint v = 0; for (int i = 0; i < 4; i++) v |= (uint)buffer[at + i] << (8 * i); return v; }
        public int Int() => (int)UInt();
        public ulong ULong() { int at = Take(8); ulong v = 0; for (int i = 0; i < 8; i++) v |= (ulong)buffer[at + i] << (8 * i); return v; }
        public long Long() => (long)ULong();
        public double Double() => BitConverter.Int64BitsToDouble(Long());

        public float Float()
        {
            byte[] raw = Raw(4);
            if (!BitConverter.IsLittleEndian) Array.Reverse(raw);
            return BitConverter.ToSingle(raw, 0);
        }

        public uint Packed()
        {
            uint value = 0;
            for (int shift = 0; shift < 35; shift += 7)
            {
                byte b = Byte();
                if (shift == 28 && b > 0x0F) break; // more than 32 bits
                value |= (uint)(b & 0x7F) << shift;
                if (b < 0x80) return value;
            }
            throw new InvalidDataException("The message holds a number that is too long.");
        }

        public string String() { byte[] raw = Bytes(); return raw == null ? null : Encoding.UTF8.GetString(raw); }

        public byte[] Bytes()
        {
            uint length = Packed();
            if (length == 0) return null;
            if (length - 1 > (uint)Remaining) throw new InvalidDataException("The message is shorter than expected.");
            return Raw((int)length - 1);
        }

        public byte[] Raw(int count) { int at = Take(count); var result = new byte[count]; Buffer.BlockCopy(buffer, at, result, 0, count); return result; }
        public byte[] Rest() => Raw(Remaining);
    }
}
