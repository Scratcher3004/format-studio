using System.Buffers.Binary;
using System.Text;

namespace FormatStudio.Runtime;

/// <summary>
/// Writes wire primitives to a <see cref="Stream"/>. Counterpart of <see cref="FormatStreamReader"/>; same methods as
/// <see cref="FormatWriter"/>. Wrap unbuffered streams (sockets, files) in a <see cref="BufferedStream"/>.
/// </summary>
public sealed class FormatStreamWriter(Stream stream)
{
    private readonly byte[] _scratch = new byte[16];

    /// <summary>Number of bytes written by this writer.</summary>
    public long Written { get; private set; }

    public static int Utf8Length(string value) => Encoding.UTF8.GetByteCount(value);

    private Span<byte> Get(int count) => _scratch.AsSpan(0, count);

    private void Put(int count)
    {
        stream.Write(_scratch, 0, count);
        Written += count;
    }

    public void WriteBytes(ReadOnlySpan<byte> bytes)
    {
        stream.Write(bytes);
        Written += bytes.Length;
    }

    public void WriteBool(bool value) => WriteU8(value ? (byte)1 : (byte)0);

    public void WriteU8(byte value)
    {
        stream.WriteByte(value);
        Written++;
    }

    public void WriteI8(sbyte value) => WriteU8((byte)value);

    /// <summary>Writes the low <paramref name="size"/> bytes of <paramref name="bits"/>, which hold a 24 or 40 bit integer.</summary>
    private void WriteOdd(int size, bool big, ulong bits)
    {
        var span = Get(size);
        for (var i = 0; i < size; i++) span[big ? size - 1 - i : i] = (byte)(bits >> (8 * i));
        Put(size);
    }

    public void WriteU16LE(ushort value) { BinaryPrimitives.WriteUInt16LittleEndian(Get(2), value); Put(2); }
    public void WriteU16BE(ushort value) { BinaryPrimitives.WriteUInt16BigEndian(Get(2), value); Put(2); }
    public void WriteI16LE(short value) { BinaryPrimitives.WriteInt16LittleEndian(Get(2), value); Put(2); }
    public void WriteI16BE(short value) { BinaryPrimitives.WriteInt16BigEndian(Get(2), value); Put(2); }
    public void WriteU24LE(uint value) { WriteOdd(3, false, value); }
    public void WriteU24BE(uint value) { WriteOdd(3, true, value); }
    public void WriteI24LE(int value) { WriteOdd(3, false, unchecked((uint)value)); }
    public void WriteI24BE(int value) { WriteOdd(3, true, unchecked((uint)value)); }
    public void WriteU32LE(uint value) { BinaryPrimitives.WriteUInt32LittleEndian(Get(4), value); Put(4); }
    public void WriteU32BE(uint value) { BinaryPrimitives.WriteUInt32BigEndian(Get(4), value); Put(4); }
    public void WriteI32LE(int value) { BinaryPrimitives.WriteInt32LittleEndian(Get(4), value); Put(4); }
    public void WriteI32BE(int value) { BinaryPrimitives.WriteInt32BigEndian(Get(4), value); Put(4); }
    public void WriteU40LE(ulong value) { WriteOdd(5, false, value); }
    public void WriteU40BE(ulong value) { WriteOdd(5, true, value); }
    public void WriteI40LE(long value) { WriteOdd(5, false, unchecked((ulong)value)); }
    public void WriteI40BE(long value) { WriteOdd(5, true, unchecked((ulong)value)); }
    public void WriteU64LE(ulong value) { BinaryPrimitives.WriteUInt64LittleEndian(Get(8), value); Put(8); }
    public void WriteU64BE(ulong value) { BinaryPrimitives.WriteUInt64BigEndian(Get(8), value); Put(8); }
    public void WriteI64LE(long value) { BinaryPrimitives.WriteInt64LittleEndian(Get(8), value); Put(8); }
    public void WriteI64BE(long value) { BinaryPrimitives.WriteInt64BigEndian(Get(8), value); Put(8); }
    public void WriteF16LE(Half value) { BinaryPrimitives.WriteHalfLittleEndian(Get(2), value); Put(2); }
    public void WriteF16BE(Half value) { BinaryPrimitives.WriteHalfBigEndian(Get(2), value); Put(2); }
    public void WriteF32LE(float value) { BinaryPrimitives.WriteSingleLittleEndian(Get(4), value); Put(4); }
    public void WriteF32BE(float value) { BinaryPrimitives.WriteSingleBigEndian(Get(4), value); Put(4); }
    public void WriteF64LE(double value) { BinaryPrimitives.WriteDoubleLittleEndian(Get(8), value); Put(8); }
    public void WriteF64BE(double value) { BinaryPrimitives.WriteDoubleBigEndian(Get(8), value); Put(8); }

    public void WriteVarUInt32(uint value) => WriteVarUInt64(value);

    public void WriteVarUInt64(ulong value)
    {
        var count = 0;
        while (value >= 0x80)
        {
            _scratch[count++] = (byte)(value | 0x80);
            value >>= 7;
        }

        _scratch[count++] = (byte)value;
        Put(count);
    }

    public void WriteVarInt32(int value) => WriteVarUInt32((uint)value);
    public void WriteVarInt64(long value) => WriteVarUInt64((ulong)value);
    public void WriteZigZag32(int value) => WriteVarUInt32((uint)((value << 1) ^ (value >> 31)));
    public void WriteZigZag64(long value) => WriteVarUInt64((ulong)((value << 1) ^ (value >> 63)));

    public void WriteUuidLE(Guid value)
    {
        Span<byte> big = stackalloc byte[16];
        value.TryWriteBytes(big, bigEndian: true, out _);
        var span = Get(16);
        BinaryPrimitives.WriteUInt64LittleEndian(span, BinaryPrimitives.ReadUInt64BigEndian(big));
        BinaryPrimitives.WriteUInt64LittleEndian(span[8..], BinaryPrimitives.ReadUInt64BigEndian(big[8..]));
        Put(16);
    }

    public void WriteUuidBE(Guid value)
    {
        value.TryWriteBytes(Get(16), bigEndian: true, out _);
        Put(16);
    }

    /// <summary>Writes the UTF-8 bytes only; the caller writes the length.</summary>
    public void WriteUtf8(string value) => WriteBytes(Encoding.UTF8.GetBytes(value));

    /// <summary>
    /// Writes the UTF-8 bytes, then <paramref name="pad"/> bytes up to <paramref name="byteCount"/>; the caller checks that
    /// the string fits.
    /// </summary>
    public void WriteUtf8Padded(string value, int byteCount, byte pad)
    {
        WriteUtf8(value);
        for (var i = Utf8Length(value); i < byteCount; i++) WriteU8(pad);
    }

    /// <summary>The number of bytes <see cref="WriteString"/> writes for a string.</summary>
    public static int ByteLength(string value, FormatEncoding encoding) => TextCodec.ByteCount(value, encoding);

    /// <summary>Writes the bytes only; the caller writes the length. Characters the encoding doesn't have are errors.</summary>
    public void WriteString(string value, FormatEncoding encoding) => WriteBytes(TextCodec.Encode(value, encoding));

    /// <summary>Writes the bytes, then <paramref name="pad"/> bytes up to <paramref name="byteCount"/>; the caller checks that the string fits.</summary>
    public void WriteStringPadded(string value, int byteCount, byte pad, FormatEncoding encoding)
    {
        var bytes = TextCodec.Encode(value, encoding);
        WriteBytes(bytes);
        for (var i = bytes.Length; i < byteCount; i++) WriteU8(pad);
    }

    public void WriteStringZero(string value, FormatEncoding encoding)
    {
        WriteString(value, encoding);
        WriteU8(0);
    }

    /// <summary>Writes <paramref name="count"/> bytes of <paramref name="pattern"/> repeated: the fill of a sized region.</summary>
    public void WriteFill(ReadOnlySpan<byte> pattern, int count)
    {
        for (var i = 0; i < count; i++) WriteU8(pattern[i % pattern.Length]);
    }

    /// <summary>
    /// Writes the padding of an align field: <paramref name="fill"/> repeated up to the next multiple of <paramref name="to"/>,
    /// counted from <paramref name="start"/> (an earlier <see cref="Written"/>). A <paramref name="max"/> of 0 or more is the
    /// most bytes the content before the padding may take.
    /// </summary>
    public void Align(long start, int to, ReadOnlySpan<byte> fill, long max)
    {
        var content = Written - start;
        if (max >= 0 && content > max) throw new FormatDataException($"The content is {content} bytes, but the region can have at most {max}");
        WriteFill(fill, (int)((to - content % to) % to));
    }

    public void WriteUtf8Zero(string value)
    {
        WriteUtf8(value);
        WriteU8(0);
    }
}
