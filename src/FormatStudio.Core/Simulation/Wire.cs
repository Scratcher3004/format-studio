using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using FormatStudio.Model;

namespace FormatStudio.Simulation;

/// <summary>A decoding error at a byte offset.</summary>
public sealed class DecodeException(string message, int offset, string? path = null) : Exception(message)
{
    public int Offset { get; } = offset;
    public string? Path { get; set; } = path;
}

/// <summary>An encoding error: the value doesn't fit the format.</summary>
public sealed class EncodeException(string message, string? path = null) : Exception(message)
{
    public string? Path { get; set; } = path;
}

/// <summary>
/// Reads primitives from a byte array, with nested limits for length-delimited sections. <see cref="BeginBits"/> switches to
/// bit mode (the first bit read is <c>0x80</c> of the byte), until <see cref="EndBits"/> consumes the padding and returns to
/// bytes. Reading bytes in bit mode is a programming error and throws <see cref="InvalidOperationException"/>.
/// </summary>
public sealed class WireReader(byte[] data)
{
    private readonly Stack<int> _limits = new();
    private int _position;
    private int _bit;

    public byte[] Data { get; } = data;

    /// <summary>The next byte; in bit mode the byte holding the next bit.</summary>
    public int Position
    {
        get => _position;
        set
        {
            if (InBits) throw new InvalidOperationException("The position can't be set in bit mode");
            _position = value;
        }
    }

    public bool InBits { get; private set; }

    /// <summary>The position in bits; in byte mode always a multiple of 8.</summary>
    public long BitPosition => (long)_position * 8 + _bit;

    /// <summary>The bits left in the current limit.</summary>
    public long BitsRemaining => (long)Remaining * 8 - _bit;

    public int Limit => _limits.Count > 0 ? _limits.Peek() : Data.Length;
    public int Remaining => Limit - _position;

    public void PushLimit(int length)
    {
        if (length < 0 || length > Remaining) throw Error($"Length {length} exceeds the {Remaining} remaining bytes");
        _limits.Push(_position + length);
    }

    public void PopLimit() => _limits.Pop();

    public DecodeException Error(string message) => new(message, _position);

    public ReadOnlySpan<byte> Take(int count)
    {
        if (InBits) throw new InvalidOperationException("Bytes can't be read in bit mode");
        if (count < 0 || count > Remaining) throw Error($"Needs {count} bytes, {Remaining} remaining");
        var span = Data.AsSpan(_position, count);
        _position += count;
        return span;
    }

    /// <summary>Starts reading bits at the current byte. Bit regions don't nest.</summary>
    public void BeginBits()
    {
        if (InBits) throw new InvalidOperationException("Already in bit mode");
        InBits = true;
        _bit = 0;
    }

    /// <summary>Reads <paramref name="count"/> (0 to 64) bits, the first one as the most significant.</summary>
    public ulong ReadBits(int count)
    {
        if (!InBits) throw new InvalidOperationException("Not in bit mode");
        if (count is < 0 or > 64) throw new ArgumentOutOfRangeException(nameof(count), count, "A bit count is 0 to 64");
        if (count > BitsRemaining) throw Error($"Needs {count} bits, {BitsRemaining} remaining");
        ulong result = 0;
        while (count > 0)
        {
            var take = Math.Min(count, 8 - _bit);
            var chunk = (Data[_position] >> (8 - _bit - take)) & ((1 << take) - 1);
            result = (result << take) | (uint)chunk;
            count -= take;
            _bit += take;
            if (_bit != 8) continue;
            _bit = 0;
            _position++;
        }

        return result;
    }

    public bool ReadBit() => ReadBits(1) != 0;

    /// <summary>
    /// Reads a variable length integer of groups: a continue bit and <paramref name="group"/> (1 to 7) data bits, the least
    /// significant group first. The value has at most <paramref name="maxBits"/> (1 to 64) bits, so a group sequence is
    /// at most <c>ceil(maxBits / group)</c> groups long; more, or a value above the limit, is an error. A <c>0</c> group after
    /// the first is accepted, but <paramref name="minimal"/> is <see langword="false"/>: writing the value again is shorter.
    /// </summary>
    public ulong ReadBitVar(int group, int maxBits, out bool minimal)
    {
        CheckBitVar(group, maxBits);
        var limit = (maxBits + group - 1) / group;
        ulong value = 0;
        ulong last;
        var groups = 0;
        bool more;
        do
        {
            more = ReadBit();
            last = ReadBits(group);
            if (last != 0)
            {
                var shift = groups * group;
                if (shift >= maxBits || shift + 64 - System.Numerics.BitOperations.LeadingZeroCount(last) > maxBits)
                    throw Error($"VarInt is too long: the value has more than {maxBits} bits");
                value |= last << shift;
            }

            groups++;
            if (more && groups == limit) throw Error($"VarInt is too long: more than {limit} groups of {group} bits for {maxBits} bits");
        }
        while (more);

        minimal = groups == 1 || last != 0;
        return value;
    }

    internal static void CheckBitVar(int group, int maxBits)
    {
        if (group is < 1 or > 7) throw new ArgumentOutOfRangeException(nameof(group), group, "A bitvar group is 1 to 7 bits");
        if (maxBits is < 1 or > 64) throw new ArgumentOutOfRangeException(nameof(maxBits), maxBits, "A bitvar has 1 to 64 bits");
    }

    /// <summary>
    /// Leaves bit mode and consumes the padding up to the next byte boundary: the top <c>Bits</c> bits of <paramref name="fill"/>
    /// are expected, a whole byte if already at a boundary and <paramref name="always"/>, none if not. The padding is
    /// returned (<c>Got</c> against <c>Expected</c>, both right aligned) and is for the caller to check. A missing padding
    /// byte is a <see cref="DecodeException"/>; the reader has left bit mode then too.
    /// </summary>
    public (int Bits, ulong Got, ulong Expected) EndBits(byte fill, bool always)
    {
        if (!InBits) throw new InvalidOperationException("Not in bit mode");
        var used = _bit;
        var bits = (8 - used) % 8;
        if (always && bits == 0) bits = 8;
        InBits = false;
        _bit = 0;
        if (bits == 0) return (0, 0, 0);
        if (Remaining < 1) throw Error($"Needs {bits} padding bits, 0 remaining");
        var got = (ulong)(Data[_position] & ((1 << bits) - 1));
        _position++;
        return (bits, got, (ulong)(fill >> (8 - bits)));
    }

    public byte ReadByte() => Take(1)[0];

    public ulong ReadVarUInt(int maxBits)
    {
        ulong result = 0;
        for (var shift = 0; shift < maxBits; shift += 7)
        {
            var b = ReadByte();
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                if (maxBits < 64 && result >> maxBits != 0) throw Error($"Varint exceeds {maxBits} bits");
                return result;
            }
        }

        throw Error($"Varint longer than {(maxBits + 6) / 7} bytes");
    }

    /// <summary>Reads an integer primitive as a signed or unsigned 64-bit value packed in a decimal.</summary>
    public decimal ReadInteger(PrimitiveKind kind, Endian endian)
    {
        var big = endian == Endian.Big;
        return kind switch
        {
            PrimitiveKind.Bool or PrimitiveKind.U8 => ReadByte(),
            PrimitiveKind.I8 => (sbyte)ReadByte(),
            PrimitiveKind.U16 => big ? BinaryPrimitives.ReadUInt16BigEndian(Take(2)) : BinaryPrimitives.ReadUInt16LittleEndian(Take(2)),
            PrimitiveKind.I16 => big ? BinaryPrimitives.ReadInt16BigEndian(Take(2)) : BinaryPrimitives.ReadInt16LittleEndian(Take(2)),
            PrimitiveKind.U24 or PrimitiveKind.I24 or PrimitiveKind.U40 or PrimitiveKind.I40 => ReadOddInteger(kind, big),
            PrimitiveKind.U32 => big ? BinaryPrimitives.ReadUInt32BigEndian(Take(4)) : BinaryPrimitives.ReadUInt32LittleEndian(Take(4)),
            PrimitiveKind.I32 => big ? BinaryPrimitives.ReadInt32BigEndian(Take(4)) : BinaryPrimitives.ReadInt32LittleEndian(Take(4)),
            PrimitiveKind.U64 => big ? BinaryPrimitives.ReadUInt64BigEndian(Take(8)) : BinaryPrimitives.ReadUInt64LittleEndian(Take(8)),
            PrimitiveKind.I64 => big ? BinaryPrimitives.ReadInt64BigEndian(Take(8)) : BinaryPrimitives.ReadInt64LittleEndian(Take(8)),
            PrimitiveKind.VarUInt32 => (uint)ReadVarUInt(32),
            PrimitiveKind.VarUInt64 => ReadVarUInt(64),
            PrimitiveKind.VarInt32 => (int)(uint)ReadVarUInt(32),
            PrimitiveKind.VarInt64 => (long)ReadVarUInt(64),
            PrimitiveKind.ZigZag32 => ZigZag32((uint)ReadVarUInt(32)),
            PrimitiveKind.ZigZag64 => ZigZag64(ReadVarUInt(64)),
            _ => throw new InvalidOperationException($"{kind} is not an integer"),
        };
    }

    /// <summary>Reads a 3 or 5 byte integer and sign extends the signed kinds.</summary>
    private decimal ReadOddInteger(PrimitiveKind kind, bool big)
    {
        var size = Primitives.MinWireSize(kind);
        var bytes = Take(size);
        ulong value = 0;
        for (var i = 0; i < size; i++) value |= (ulong)bytes[big ? size - 1 - i : i] << (8 * i);
        if (!Primitives.IsSigned(kind)) return value;
        var shift = 64 - 8 * size;
        return (long)(value << shift) >> shift;
    }

    private static int ZigZag32(uint value) => (int)(value >> 1) ^ -(int)(value & 1);
    private static long ZigZag64(ulong value) => (long)(value >> 1) ^ -(long)(value & 1);

    public double ReadFloat(PrimitiveKind kind, Endian endian) => (kind, endian) switch
    {
        (PrimitiveKind.F16, Endian.Big) => (double)BinaryPrimitives.ReadHalfBigEndian(Take(2)),
        (PrimitiveKind.F16, _) => (double)BinaryPrimitives.ReadHalfLittleEndian(Take(2)),
        (PrimitiveKind.F32, Endian.Big) => BinaryPrimitives.ReadSingleBigEndian(Take(4)),
        (PrimitiveKind.F32, _) => BinaryPrimitives.ReadSingleLittleEndian(Take(4)),
        (PrimitiveKind.F64, Endian.Big) => BinaryPrimitives.ReadDoubleBigEndian(Take(8)),
        _ => BinaryPrimitives.ReadDoubleLittleEndian(Take(8)),
    };

    /// <summary>Reads a UUID as two 64-bit halves (most significant first) in the given byte order.</summary>
    public string ReadUuid(Endian endian)
    {
        var bytes = Take(16);
        var msb = endian == Endian.Big ? BinaryPrimitives.ReadUInt64BigEndian(bytes) : BinaryPrimitives.ReadUInt64LittleEndian(bytes);
        var lsb = endian == Endian.Big ? BinaryPrimitives.ReadUInt64BigEndian(bytes[8..]) : BinaryPrimitives.ReadUInt64LittleEndian(bytes[8..]);
        var hex = msb.ToString("x16") + lsb.ToString("x16");
        return $"{hex[..8]}-{hex[8..12]}-{hex[12..16]}-{hex[16..20]}-{hex[20..]}";
    }

    /// <summary>A string of <paramref name="byteCount"/> bytes, without its padding (see <see cref="Strings.Unpad"/>).</summary>
    public string ReadString(int byteCount, StringEncoding encoding, StringPadding padding = StringPadding.None, char pad = '\0') =>
        Strings.Decode(Strings.Unpad(Take(byteCount), padding, pad, encoding), encoding);
}

/// <summary>
/// Writes primitives to a growable buffer. In bit mode (<see cref="BeginBits"/> to <see cref="EndBits"/>) the first bit
/// written is <c>0x80</c> of the byte; the partial byte is part of <see cref="Length"/> and <see cref="Written"/> from its
/// first bit on. Writing bytes in bit mode is a programming error and throws <see cref="InvalidOperationException"/>.
/// </summary>
public sealed class WireWriter
{
    private byte[] _buffer = new byte[256];
    private int _bitsUsed;

    public int Length { get; private set; }

    public bool InBits { get; private set; }

    /// <summary>The bits written; in byte mode always a multiple of 8.</summary>
    public long BitPosition => _bitsUsed == 0 ? (long)Length * 8 : (long)(Length - 1) * 8 + _bitsUsed;

    public byte[] ToArray() => _buffer.AsSpan(0, Length).ToArray();

    public ReadOnlySpan<byte> Written => _buffer.AsSpan(0, Length);

    private Span<byte> Grow(int count)
    {
        if (InBits) throw new InvalidOperationException("Bytes can't be written in bit mode");
        return Allocate(count);
    }

    private Span<byte> Allocate(int count)
    {
        if (Length + count > _buffer.Length) Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, Length + count));
        var span = _buffer.AsSpan(Length, count);
        Length += count;
        return span;
    }

    public void WriteByte(byte value) => Grow(1)[0] = value;

    public void WriteBytes(ReadOnlySpan<byte> bytes) => bytes.CopyTo(Grow(bytes.Length));

    /// <summary>Starts writing bits at the current byte. Bit regions don't nest.</summary>
    public void BeginBits()
    {
        if (InBits) throw new InvalidOperationException("Already in bit mode");
        InBits = true;
    }

    /// <summary>Writes the low <paramref name="count"/> (0 to 64) bits of <paramref name="value"/>, the highest of them first.</summary>
    public void WriteBits(ulong value, int count)
    {
        if (!InBits) throw new InvalidOperationException("Not in bit mode");
        if (count is < 0 or > 64) throw new ArgumentOutOfRangeException(nameof(count), count, "A bit count is 0 to 64");
        if (count < 64 && value >> count != 0) throw new EncodeException($"{value} doesn't fit {count} bits");
        while (count > 0)
        {
            if (_bitsUsed == 0) Allocate(1)[0] = 0;
            var free = 8 - _bitsUsed;
            var take = Math.Min(count, free);
            var chunk = (int)(value >> (count - take)) & ((1 << take) - 1);
            _buffer[Length - 1] |= (byte)(chunk << (free - take));
            count -= take;
            _bitsUsed = (_bitsUsed + take) & 7;
        }
    }

    public void WriteBit(bool value) => WriteBits(value ? 1UL : 0UL, 1);

    /// <summary>
    /// Writes a variable length integer, see <see cref="WireReader.ReadBitVar"/>. Unlike Kotlin's <c>writeVarInt</c>, which
    /// writes nothing for 0, 0 is one group, so it reads back. The value must have at most <paramref name="maxBits"/> bits.
    /// </summary>
    public void WriteBitVar(ulong value, int group, int maxBits)
    {
        WireReader.CheckBitVar(group, maxBits);
        if (!InBits) throw new InvalidOperationException("Not in bit mode");
        if (maxBits < 64 && value >> maxBits != 0) throw new EncodeException($"{value} doesn't fit a bitvar of {maxBits} bits");
        var mask = (1UL << group) - 1;
        do
        {
            var data = value & mask;
            value >>= group;
            WriteBit(value != 0);
            WriteBits(data, group);
        }
        while (value != 0);
    }

    /// <summary>As <see cref="WriteBitVar(ulong,int,int)"/>, for a value that may be negative or fractional, which is an error.</summary>
    public void WriteBitVar(decimal value, int group, int maxBits)
    {
        if (value < 0 || value != decimal.Truncate(value) || value > ulong.MaxValue) throw new EncodeException($"{value} doesn't fit a bitvar of {maxBits} bits");
        WriteBitVar((ulong)value, group, maxBits);
    }

    /// <summary>
    /// Leaves bit mode and writes the padding up to the next byte boundary: the top bits of <paramref name="fill"/>, a whole
    /// byte if already at a boundary and <paramref name="always"/>, none if not. Returns the number of padding bits.
    /// </summary>
    public int EndBits(byte fill, bool always)
    {
        if (!InBits) throw new InvalidOperationException("Not in bit mode");
        var bits = (8 - _bitsUsed) % 8;
        if (always && bits == 0) bits = 8;
        if (bits > 0) WriteBits((ulong)(fill >> (8 - bits)), bits);
        InBits = false;
        return bits;
    }

    public void WriteVarUInt(ulong value)
    {
        while (value >= 0x80)
        {
            WriteByte((byte)(value | 0x80));
            value >>= 7;
        }

        WriteByte((byte)value);
    }

    /// <summary>Writes an integer primitive. The value must be in range (see <see cref="Primitives.Range"/>).</summary>
    public void WriteInteger(PrimitiveKind kind, Endian endian, decimal value)
    {
        var (min, max) = Primitives.Range(kind);
        if (value < min || value > max || value != decimal.Truncate(value))
            throw new EncodeException($"{value} doesn't fit {Primitives.Name(kind)}");
        var big = endian == Endian.Big;
        switch (kind)
        {
            case PrimitiveKind.Bool or PrimitiveKind.U8: WriteByte((byte)value); break;
            case PrimitiveKind.I8: WriteByte((byte)(sbyte)value); break;
            case PrimitiveKind.U16:
                if (big) BinaryPrimitives.WriteUInt16BigEndian(Grow(2), (ushort)value);
                else BinaryPrimitives.WriteUInt16LittleEndian(Grow(2), (ushort)value);
                break;
            case PrimitiveKind.I16:
                if (big) BinaryPrimitives.WriteInt16BigEndian(Grow(2), (short)value);
                else BinaryPrimitives.WriteInt16LittleEndian(Grow(2), (short)value);
                break;
            case PrimitiveKind.U24 or PrimitiveKind.I24 or PrimitiveKind.U40 or PrimitiveKind.I40:
                WriteOddInteger(Primitives.MinWireSize(kind), big, unchecked((ulong)(long)value));
                break;
            case PrimitiveKind.U32:
                if (big) BinaryPrimitives.WriteUInt32BigEndian(Grow(4), (uint)value);
                else BinaryPrimitives.WriteUInt32LittleEndian(Grow(4), (uint)value);
                break;
            case PrimitiveKind.I32:
                if (big) BinaryPrimitives.WriteInt32BigEndian(Grow(4), (int)value);
                else BinaryPrimitives.WriteInt32LittleEndian(Grow(4), (int)value);
                break;
            case PrimitiveKind.U64:
                if (big) BinaryPrimitives.WriteUInt64BigEndian(Grow(8), (ulong)value);
                else BinaryPrimitives.WriteUInt64LittleEndian(Grow(8), (ulong)value);
                break;
            case PrimitiveKind.I64:
                if (big) BinaryPrimitives.WriteInt64BigEndian(Grow(8), (long)value);
                else BinaryPrimitives.WriteInt64LittleEndian(Grow(8), (long)value);
                break;
            case PrimitiveKind.VarUInt32 or PrimitiveKind.VarUInt64: WriteVarUInt((ulong)value); break;
            case PrimitiveKind.VarInt32: WriteVarUInt((uint)(int)value); break;
            case PrimitiveKind.VarInt64: WriteVarUInt((ulong)(long)value); break;
            case PrimitiveKind.ZigZag32:
                var i = (int)value;
                WriteVarUInt((uint)((i << 1) ^ (i >> 31)));
                break;
            case PrimitiveKind.ZigZag64:
                var l = (long)value;
                WriteVarUInt((ulong)((l << 1) ^ (l >> 63)));
                break;
            default: throw new InvalidOperationException($"{kind} is not an integer");
        }
    }

    /// <summary>Writes the low <paramref name="size"/> bytes of <paramref name="bits"/> (two's complement for negative values).</summary>
    private void WriteOddInteger(int size, bool big, ulong bits)
    {
        var span = Grow(size);
        for (var i = 0; i < size; i++) span[big ? size - 1 - i : i] = (byte)(bits >> (8 * i));
    }

    public void WriteFloat(PrimitiveKind kind, Endian endian, double value)
    {
        switch (kind, endian)
        {
            case (PrimitiveKind.F16, Endian.Big): BinaryPrimitives.WriteHalfBigEndian(Grow(2), (Half)value); break;
            case (PrimitiveKind.F16, _): BinaryPrimitives.WriteHalfLittleEndian(Grow(2), (Half)value); break;
            case (PrimitiveKind.F32, Endian.Big): BinaryPrimitives.WriteSingleBigEndian(Grow(4), (float)value); break;
            case (PrimitiveKind.F32, _): BinaryPrimitives.WriteSingleLittleEndian(Grow(4), (float)value); break;
            case (PrimitiveKind.F64, Endian.Big): BinaryPrimitives.WriteDoubleBigEndian(Grow(8), value); break;
            default: BinaryPrimitives.WriteDoubleLittleEndian(Grow(8), value); break;
        }
    }

    public void WriteUuid(Endian endian, string text)
    {
        var hex = text.Replace("-", "");
        if (hex.Length != 32 || !ulong.TryParse(hex[..16], System.Globalization.NumberStyles.HexNumber, null, out var msb)
            || !ulong.TryParse(hex[16..], System.Globalization.NumberStyles.HexNumber, null, out var lsb))
            throw new EncodeException($"'{text}' is not a UUID");
        var span = Grow(16);
        if (endian == Endian.Big)
        {
            BinaryPrimitives.WriteUInt64BigEndian(span, msb);
            BinaryPrimitives.WriteUInt64BigEndian(span[8..], lsb);
        }
        else
        {
            BinaryPrimitives.WriteUInt64LittleEndian(span, msb);
            BinaryPrimitives.WriteUInt64LittleEndian(span[8..], lsb);
        }
    }
}

public static class Strings
{
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
    private static readonly Encoding StrictAscii = Encoding.GetEncoding("us-ascii", EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    private static readonly Encoding StrictLatin1 = Encoding.GetEncoding("iso-8859-1", EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);

    public static string Decode(ReadOnlySpan<byte> bytes, StringEncoding encoding)
    {
        try
        {
            return encoding switch
            {
                StringEncoding.Utf8 => StrictUtf8.GetString(bytes),
                StringEncoding.Mutf8 => DecodeMutf8(bytes),
                StringEncoding.Ascii => StrictAscii.GetString(bytes),
                StringEncoding.Latin1 => StrictLatin1.GetString(bytes),
                StringEncoding.Utf16Le => Encoding.Unicode.GetString(bytes),
                _ => Encoding.BigEndianUnicode.GetString(bytes),
            };
        }
        catch (DecoderFallbackException e)
        {
            throw new DecodeException($"Invalid {encoding}: {e.Message}", 0);
        }
    }

    /// <summary>The most bytes one UTF-16 code unit takes: 3 in UTF-8 (a surrogate pair takes 4 for 2), 2 in UTF-16, else 1.</summary>
    public static int MaxBytesPerUnit(StringEncoding encoding) => encoding switch
    {
        StringEncoding.Utf8 or StringEncoding.Mutf8 => 3,
        StringEncoding.Utf16Le or StringEncoding.Utf16Be => 2,
        _ => 1,
    };

    /// <summary>The bytes of one code unit: 2 for UTF-16, else 1.</summary>
    public static int UnitSize(StringEncoding encoding) => encoding is StringEncoding.Utf16Le or StringEncoding.Utf16Be ? 2 : 1;

    /// <summary>A pad character as bytes; NUL is a zero code unit, also in modified UTF-8.</summary>
    public static byte[] PadUnit(char pad, StringEncoding encoding) => pad == '\0' ? new byte[UnitSize(encoding)] : Encode(pad.ToString(), encoding);

    /// <summary>
    /// The string in a padded field: up to the first NUL for <see cref="StringPadding.Terminated"/>, without the trailing
    /// pad characters for <see cref="StringPadding.Padded"/>. Pad characters are looked for at whole code units.
    /// </summary>
    public static ReadOnlySpan<byte> Unpad(ReadOnlySpan<byte> field, StringPadding padding, char pad, StringEncoding encoding)
    {
        if (padding == StringPadding.None) return field;
        var unit = PadUnit(pad, encoding);
        if (padding == StringPadding.Terminated)
        {
            for (var i = 0; i + unit.Length <= field.Length; i += unit.Length)
                if (field.Slice(i, unit.Length).SequenceEqual(unit)) return field[..i];
            return field;
        }

        var end = field.Length;
        while (end >= unit.Length && end % unit.Length == 0 && field[(end - unit.Length)..end].SequenceEqual(unit)) end -= unit.Length;
        return field[..end];
    }

    /// <summary>
    /// The index of the first byte in a padded field that a writer wouldn't have written there, or -1: for
    /// <see cref="StringPadding.Terminated"/> strings, a non-zero byte after the terminator. Trimmed pad characters are
    /// always what a writer writes.
    /// </summary>
    public static int BadPadding(ReadOnlySpan<byte> field, StringPadding padding, char pad, StringEncoding encoding)
    {
        if (padding != StringPadding.Terminated) return -1;
        var end = Unpad(field, padding, pad, encoding).Length;
        if (end == field.Length) return -1;
        var bad = field[end..].IndexOfAnyExcept((byte)0);
        return bad < 0 ? -1 : end + bad;
    }

    /// <summary>The bytes of a string; a character the encoding doesn't have (ASCII, Latin-1) throws <see cref="EncoderFallbackException"/>.</summary>
    public static byte[] Encode(string text, StringEncoding encoding) => encoding switch
    {
        StringEncoding.Utf8 => Encoding.UTF8.GetBytes(text),
        StringEncoding.Mutf8 => EncodeMutf8(text),
        StringEncoding.Ascii => StrictAscii.GetBytes(text),
        StringEncoding.Latin1 => StrictLatin1.GetBytes(text),
        StringEncoding.Utf16Le => Encoding.Unicode.GetBytes(text),
        _ => Encoding.BigEndianUnicode.GetBytes(text),
    };

    /// <summary>Java's modified UTF-8: NUL as C0 80, supplementary characters as two 3-byte surrogates.</summary>
    public static byte[] EncodeMutf8(string text)
    {
        var bytes = new List<byte>(text.Length);
        foreach (var c in text)
        {
            if (c is >= (char)1 and <= (char)0x7F)
            {
                bytes.Add((byte)c);
            }
            else if (c <= 0x7FF)
            {
                bytes.Add((byte)(0xC0 | (c >> 6)));
                bytes.Add((byte)(0x80 | (c & 0x3F)));
            }
            else
            {
                bytes.Add((byte)(0xE0 | (c >> 12)));
                bytes.Add((byte)(0x80 | ((c >> 6) & 0x3F)));
                bytes.Add((byte)(0x80 | (c & 0x3F)));
            }
        }

        return bytes.ToArray();
    }

    public static string DecodeMutf8(ReadOnlySpan<byte> bytes)
    {
        var builder = new StringBuilder(bytes.Length);
        for (var i = 0; i < bytes.Length;)
        {
            var b = bytes[i];
            if (b < 0x80)
            {
                builder.Append((char)b);
                i++;
            }
            else if ((b & 0xE0) == 0xC0 && i + 1 < bytes.Length)
            {
                builder.Append((char)(((b & 0x1F) << 6) | (bytes[i + 1] & 0x3F)));
                i += 2;
            }
            else if ((b & 0xF0) == 0xE0 && i + 2 < bytes.Length)
            {
                builder.Append((char)(((b & 0x0F) << 12) | ((bytes[i + 1] & 0x3F) << 6) | (bytes[i + 2] & 0x3F)));
                i += 3;
            }
            else
            {
                throw new DecodeException($"Invalid modified UTF-8 byte 0x{b:x2}", i);
            }
        }

        return builder.ToString();
    }
}

public static class Hex
{
    public static string Format(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(bytes);

    /// <summary>Lines of <paramref name="perLine"/> space-separated bytes, as shown in hex editors.</summary>
    public static string FormatLines(ReadOnlySpan<byte> bytes, int perLine = 16)
    {
        var builder = new StringBuilder(bytes.Length * 3);
        for (var i = 0; i < bytes.Length; i++)
        {
            if (i > 0) builder.Append(i % perLine == 0 ? '\n' : ' ');
            builder.Append(bytes[i].ToString("x2", CultureInfo.InvariantCulture));
        }

        return builder.ToString();
    }

    /// <summary>Parses hex with optional whitespace, <c>0x</c> prefixes, dashes, colons and commas.</summary>
    public static byte[] Parse(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var token in text.Split([' ', '\t', '\r', '\n', ',', ':', '-'], StringSplitOptions.RemoveEmptyEntries))
            builder.Append(token.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? token[2..] : token);
        if (builder.Length % 2 != 0) throw new System.FormatException("Odd number of hex digits");
        return Convert.FromHexString(builder.ToString());
    }
}
