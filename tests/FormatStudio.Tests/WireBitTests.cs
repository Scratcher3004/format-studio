using FormatStudio.Model;
using FormatStudio.Simulation;

namespace FormatStudio.Tests;

/// <summary>
/// Bit I/O of <see cref="WireReader"/> and <see cref="WireWriter"/>: the layout against a naive list of bits (random
/// operation sequences), the MCCS bit stream vectors (the Kotlin <c>BitStream</c> is the reference; the hex was calculated with
/// an independent port of it) and the guards.
/// </summary>
public class WireBitTests
{
    private const byte Pad = 0xB4;

    // ---- the naive model: a list of bits and the padding rule written the long way

    private static void ModelBits(List<bool> bits, ulong value, int count)
    {
        for (var i = count - 1; i >= 0; i--) bits.Add(((value >> i) & 1) != 0);
    }

    private static void ModelBitVar(List<bool> bits, ulong value, int group)
    {
        var groups = new List<ulong>();
        do
        {
            groups.Add(value & ((1UL << group) - 1));
            value >>= group;
        }
        while (value != 0);
        for (var i = 0; i < groups.Count; i++)
        {
            bits.Add(i < groups.Count - 1);
            ModelBits(bits, groups[i], group);
        }
    }

    private static void ModelPadding(List<bool> bits, byte fill, bool always)
    {
        var count = (8 - bits.Count % 8) % 8;
        if (always && count == 0) count = 8;
        for (var i = 0; i < count; i++) bits.Add(((fill >> (7 - i)) & 1) != 0);
    }

    private static byte[] ModelBytes(List<bool> bits)
    {
        var bytes = new byte[(bits.Count + 7) / 8];
        for (var i = 0; i < bits.Count; i++)
            if (bits[i]) bytes[i / 8] |= (byte)(0x80 >> (i % 8));
        return bytes;
    }

    private enum OpKind { Bits, Bit, BitVar }

    private readonly record struct Op(OpKind Kind, ulong Value, int Count, int Group = 0, int MaxBits = 0);

    private static ulong Bounded(Random random, int bits)
    {
        if (bits == 0) return 0;
        var mask = bits == 64 ? ulong.MaxValue : (1UL << bits) - 1;
        return random.Next(5) switch
        {
            0 => 0,
            1 => mask,
            2 => (ulong)random.Next(1, 8) & mask,
            3 => 1UL << random.Next(bits),
            _ => (ulong)random.NextInt64(long.MinValue, long.MaxValue) & mask,
        };
    }

    private static List<Op> RandomOps(Random random)
    {
        var ops = new List<Op>();
        for (var i = random.Next(1, 25); i > 0; i--)
        {
            switch (random.Next(4))
            {
                case 0:
                    ops.Add(new Op(OpKind.Bit, (ulong)random.Next(2), 1));
                    break;
                case 1:
                    var maxBits = random.Next(1, 65);
                    var group = random.Next(1, 8);
                    ops.Add(new Op(OpKind.BitVar, Bounded(random, maxBits), 0, group, maxBits));
                    break;
                default:
                    var width = random.Next(3) == 0 ? random.Next(0, 65) : random.Next(0, 9);
                    ops.Add(new Op(OpKind.Bits, Bounded(random, width), width));
                    break;
            }
        }

        return ops;
    }

    private static void ModelOp(List<bool> bits, Op op)
    {
        switch (op.Kind)
        {
            case OpKind.BitVar: ModelBitVar(bits, op.Value, op.Group); break;
            default: ModelBits(bits, op.Value, op.Count); break;
        }
    }

    private static void WriteOp(WireWriter writer, Op op)
    {
        switch (op.Kind)
        {
            case OpKind.Bit: writer.WriteBit(op.Value != 0); break;
            case OpKind.Bits: writer.WriteBits(op.Value, op.Count); break;
            default: writer.WriteBitVar(op.Value, op.Group, op.MaxBits); break;
        }
    }

    private static void ReadOp(WireReader reader, Op op, string context)
    {
        switch (op.Kind)
        {
            case OpKind.Bit: Assert.True((op.Value != 0) == reader.ReadBit(), context); break;
            case OpKind.Bits: Assert.True(op.Value == reader.ReadBits(op.Count), context); break;
            default:
                Assert.True(op.Value == reader.ReadBitVar(op.Group, op.MaxBits, out var minimal), context);
                Assert.True(minimal, context);
                break;
        }
    }

    [Fact]
    public void RandomOperationSequencesMatchTheListOfBits()
    {
        for (var seed = 0; seed < 4000; seed++)
        {
            var random = new Random(seed);
            var ops = RandomOps(random);
            var fill = (byte)random.Next(256);
            var always = random.Next(2) == 0;
            var prefix = random.Next(3) == 0 ? (byte)random.Next(256) : (byte?)null;
            var context = $"seed {seed}: {string.Join(", ", ops)}, fill {fill:x2}, always {always}";

            var bits = new List<bool>();
            var writer = new WireWriter();
            if (prefix is { } p) writer.WriteByte(p);
            writer.BeginBits();
            var start = writer.Length;
            foreach (var op in ops)
            {
                WriteOp(writer, op);
                ModelOp(bits, op);
                // The partial byte counts as written, so Length and Written stay valid for a sized region
                var partial = ModelBytes(bits);
                Assert.True(start + partial.Length == writer.Length, context);
                Assert.True(partial.AsSpan().SequenceEqual(writer.Written[start..]), context);
                Assert.True(start * 8L + bits.Count == writer.BitPosition, context);
            }

            var padding = writer.EndBits(fill, always);
            var bitsBefore = bits.Count;
            ModelPadding(bits, fill, always);
            var expected = ModelBytes(bits);
            writer.WriteByte(0x5A);
            var written = writer.ToArray();
            var all = (prefix is { } q ? new[] { q } : Array.Empty<byte>()).Concat(expected).Append((byte)0x5A).ToArray();
            Assert.True(all.AsSpan().SequenceEqual(written), $"{context}: {Convert.ToHexString(written)} instead of {Convert.ToHexString(all)}");
            Assert.True(padding == bits.Count - bitsBefore, context);

            var reader = new WireReader(written);
            if (prefix != null) Assert.Equal(prefix.Value, reader.ReadByte());
            reader.BeginBits();
            var bitStart = reader.BitPosition;
            long consumed = 0;
            var modelBits = new List<bool>();
            foreach (var op in ops)
            {
                ReadOp(reader, op, context);
                ModelOp(modelBits, op);
                consumed = modelBits.Count;
                Assert.True(bitStart + consumed == reader.BitPosition, context);
                Assert.True((written.Length - (prefix == null ? 0 : 1)) * 8L - consumed == reader.BitsRemaining, context);
            }

            var (count, got, want) = reader.EndBits(fill, always);
            Assert.True(count == padding && got == want, $"{context}: padding {count} bits, got {got:x}, expected {want:x}");
            Assert.True(!reader.InBits, context);
            Assert.True(reader.BitPosition == reader.Position * 8L && reader.Position == written.Length - 1, context);
            Assert.Equal(0x5A, reader.ReadByte());
        }
    }

    [Fact]
    public void ReadingRandomBytesMatchesTheListOfBits()
    {
        for (var seed = 0; seed < 2000; seed++)
        {
            var random = new Random(seed);
            var data = new byte[random.Next(1, 40)];
            random.NextBytes(data);
            var bits = new List<bool>();
            foreach (var b in data) ModelBits(bits, b, 8);
            var reader = new WireReader(data);
            reader.BeginBits();
            var position = 0;
            while (position < bits.Count)
            {
                var count = Math.Min(random.Next(0, 65), bits.Count - position);
                var expected = 0UL;
                for (var i = 0; i < count; i++) expected = (expected << 1) | (bits[position + i] ? 1UL : 0UL);
                Assert.True(expected == reader.ReadBits(count), $"seed {seed}, bit {position}, {count} bits");
                position += count;
                Assert.Equal(position, reader.BitPosition);
                Assert.Equal(bits.Count - position, reader.BitsRemaining);
            }

            Assert.Equal(0, reader.BitsRemaining);
            Assert.Throws<DecodeException>(() => reader.ReadBits(1));
        }
    }

    // ---- MCCS vectors: Hex is the full stream with the Kotlin padding (fill B4, always)

    private static string Region(Action<WireWriter> write)
    {
        var writer = new WireWriter();
        writer.BeginBits();
        write(writer);
        writer.EndBits(Pad, true);
        return Hex.Format(writer.Written).ToUpperInvariant();
    }

    [Theory]
    [InlineData("5B", 5, 3)]
    [InlineData("81B4", 8, 3)]
    [InlineData("881B", 64, 3)]
    [InlineData("88881B", 4096, 3)]
    [InlineData("E6", 5, 1)]
    [InlineData("C801B4", 200, 7)]
    [InlineData("0B", 0, 3)]
    public void BitVarVectors(string hex, ulong value, int group)
    {
        // The last row is B6: Kotlin writes nothing for 0 (B4), this writes one group, as the Kotlin reader expects
        Assert.Equal(hex, Region(w => w.WriteBitVar(value, group, 32)));

        var reader = new WireReader(Hex.Parse(hex));
        reader.BeginBits();
        Assert.Equal(value, reader.ReadBitVar(group, 32, out var minimal));
        Assert.True(minimal);
        var (_, got, expected) = reader.EndBits(Pad, true);
        Assert.Equal(expected, got);
        Assert.Equal(hex.Length / 2, reader.Position);
    }

    [Fact]
    public void AnEmptyRegionVector()
    {
        Assert.Equal("B4", Region(_ => { }));
    }

    [Fact]
    public void LeafVectors()
    {
        Assert.Equal("DA", Region(w => w.WriteBit(true)));
        Assert.Equal("FFB4", Region(w => w.WriteBits(0xFF, 8)));
        // B11: uint 3 = 5, bit 1, uint 10 = 0x2A5, bitvar(3) = 5
        Assert.Equal("BA956D", Region(w =>
        {
            w.WriteBits(5, 3);
            w.WriteBit(true);
            w.WriteBits(0x2A5, 10);
            w.WriteBitVar(5, 3, 32);
        }));

        var reader = new WireReader(Hex.Parse("BA 95 6D"));
        reader.BeginBits();
        Assert.Equal(5UL, reader.ReadBits(3));
        Assert.True(reader.ReadBit());
        Assert.Equal(0x2A5UL, reader.ReadBits(10));
        Assert.Equal(5UL, reader.ReadBitVar(3, 32, out _));
        var (bits, got, expected) = reader.EndBits(Pad, true);
        Assert.Equal((6, expected), (bits, got));
        Assert.Equal(3, reader.Position);
    }

    [Fact]
    public void InvalidPaddingIsReportedToTheCaller()
    {
        // D4: R3 with the last bit flipped; D6: aligned and the last byte not B4
        var reader = new WireReader(Hex.Parse("B7"));
        reader.BeginBits();
        Assert.True(reader.ReadBit());
        var (bits, got, expected) = reader.EndBits(Pad, true);
        Assert.Equal((7, 0x37UL, 0x5AUL), (bits, got, expected));

        reader = new WireReader(Hex.Parse("4D 00"));
        reader.BeginBits();
        Assert.Equal(0x4DUL, reader.ReadBits(8));
        Assert.Equal((8, 0UL, 0xB4UL), reader.EndBits(Pad, true));
    }

    [Fact]
    public void TheRegionEndsWhereItsPaddingEnds()
    {
        // D5: the bytes after the padding belong to the enclosing stream (one bit, 1, and its padding is DA)
        var reader = new WireReader(Hex.Parse("DA FF FF"));
        reader.BeginBits();
        Assert.True(reader.ReadBit());
        var (bits, got, expected) = reader.EndBits(Pad, true);
        Assert.Equal((7, expected), (bits, got));
        Assert.Equal(1, reader.Position);
        Assert.Equal(0xFF, reader.ReadByte());
    }

    // ---- padding

    [Fact]
    public void PaddingIsTheTopBitsOfTheFill()
    {
        foreach (var used in Enumerable.Range(0, 9))
        {
            foreach (var always in new[] { false, true })
            {
                var writer = new WireWriter();
                writer.BeginBits();
                writer.WriteBits(0, used);
                var bits = writer.EndBits(0xB4, always);
                var expectedBits = used % 8 != 0 ? 8 - used % 8 : always ? 8 : 0;
                Assert.Equal(expectedBits, bits);
                var bytes = writer.ToArray();
                Assert.Equal((used + expectedBits) / 8, bytes.Length);
                if (expectedBits == 0) continue;
                // The padding is the end of 10110100, the one byte after it being the whole of it
                var last = bytes[^1];
                Assert.Equal((0xB4 >> (8 - expectedBits)), last & ((1 << expectedBits) - 1));
            }
        }
    }

    [Fact]
    public void AnAlignedEndWithAlwaysWritesAndReadsAWholeByte()
    {
        var writer = new WireWriter();
        writer.BeginBits();
        writer.WriteBits(0xAB, 8);
        Assert.Equal(1, writer.Length);
        Assert.Equal(8, writer.EndBits(Pad, true));
        Assert.Equal("abb4", Hex.Format(writer.Written));

        var reader = new WireReader(writer.ToArray());
        reader.BeginBits();
        Assert.Equal(0xABUL, reader.ReadBits(8));
        Assert.Equal((8, 0xB4UL, 0xB4UL), reader.EndBits(Pad, true));
        Assert.Equal(2, reader.Position);
    }

    [Fact]
    public void AnAlignedEndWithoutAlwaysWritesAndReadsNothing()
    {
        foreach (var bits in new[] { 0, 8, 16 })
        {
            var writer = new WireWriter();
            writer.WriteByte(0x11);
            writer.BeginBits();
            writer.WriteBits(0, bits);
            Assert.Equal(0, writer.EndBits(Pad, false));
            Assert.Equal(1 + bits / 8, writer.Length);

            var reader = new WireReader(writer.ToArray());
            reader.ReadByte();
            reader.BeginBits();
            reader.ReadBits(bits);
            Assert.Equal((0, 0UL, 0UL), reader.EndBits(Pad, false));
            Assert.Equal(1 + bits / 8, reader.Position);
        }
    }

    [Fact]
    public void AnEmptyRegionWithAlwaysIsOnePaddingByte()
    {
        Assert.Equal("B4", Region(_ => { }));
        var reader = new WireReader([Pad]);
        reader.BeginBits();
        Assert.Equal((8, 0xB4UL, 0xB4UL), reader.EndBits(Pad, true));
        Assert.Equal(0, reader.Remaining);
    }

    [Fact]
    public void AZeroFillIsZeroPadding()
    {
        var writer = new WireWriter();
        writer.BeginBits();
        writer.WriteBits(0b111, 3);
        Assert.Equal(5, writer.EndBits(0, false));
        Assert.Equal("e0", Hex.Format(writer.Written));
    }

    [Fact]
    public void AMissingPaddingByteIsADecodeError()
    {
        var reader = new WireReader([0xFF]);
        reader.BeginBits();
        reader.ReadBits(8);
        Assert.Throws<DecodeException>(() => reader.EndBits(Pad, true));
        // The reader is not stuck in bit mode, so a handler or a finally block can go on
        Assert.False(reader.InBits);
        Assert.Equal(1, reader.Position);
    }

    // ---- bit width and groups

    [Fact]
    public void FullWidthsRoundTrip()
    {
        var writer = new WireWriter();
        writer.BeginBits();
        writer.WriteBits(ulong.MaxValue, 64);
        writer.WriteBits(0x0123456789ABCDEFUL, 64);
        writer.WriteBits(1, 1);
        writer.WriteBits(0, 0);
        writer.WriteBits(0x1FFFFFFFFFFFFFFFUL, 61);
        writer.EndBits(0, false);
        var reader = new WireReader(writer.ToArray());
        reader.BeginBits();
        Assert.Equal(ulong.MaxValue, reader.ReadBits(64));
        Assert.Equal(0x0123456789ABCDEFUL, reader.ReadBits(64));
        Assert.Equal(1UL, reader.ReadBits(1));
        Assert.Equal(0UL, reader.ReadBits(0));
        Assert.Equal(0x1FFFFFFFFFFFFFFFUL, reader.ReadBits(61));
    }

    [Fact]
    public void ABitVarOfSixtyFourBitsRoundTrips()
    {
        foreach (var group in Enumerable.Range(1, 7))
        {
            var writer = new WireWriter();
            writer.BeginBits();
            writer.WriteBitVar(ulong.MaxValue, group, 64);
            writer.WriteBitVar(0, group, 64);
            writer.EndBits(0, false);
            var reader = new WireReader(writer.ToArray());
            reader.BeginBits();
            Assert.Equal(ulong.MaxValue, reader.ReadBitVar(group, 64, out var minimal));
            Assert.True(minimal);
            Assert.Equal(0UL, reader.ReadBitVar(group, 64, out minimal));
            Assert.True(minimal);
        }
    }

    [Fact]
    public void ANonMinimalBitVarIsAcceptedAndReportedAsNotMinimal()
    {
        // bitvar(3): [continue, 101] [stop, 000] is 5 with a useless last group; written again it is [stop, 101]
        var reader = new WireReader(Hex.Parse("D0"));
        reader.BeginBits();
        Assert.Equal(5UL, reader.ReadBitVar(3, 32, out var minimal));
        Assert.False(minimal);
        reader.EndBits(0, false);

        reader = new WireReader(Hex.Parse("00"));
        reader.BeginBits();
        Assert.Equal(0UL, reader.ReadBitVar(3, 32, out minimal));
        Assert.True(minimal);
    }

    [Fact]
    public void ABitVarWhichIsTooLongIsAnError()
    {
        // bitvar(3), max 32: 11 groups cover 33 bits, a twelfth is too many; endless continue bits are a bounded error
        var endless = new WireReader(Enumerable.Repeat((byte)0xFF, 64).ToArray());
        endless.BeginBits();
        Assert.Contains("VarInt is too long", Assert.Throws<DecodeException>(() => endless.ReadBitVar(3, 32, out _)).Message);

        var zeros = new WireReader(Enumerable.Repeat((byte)0x88, 64).ToArray());
        zeros.BeginBits();
        Assert.Contains("VarInt is too long", Assert.Throws<DecodeException>(() => zeros.ReadBitVar(3, 32, out _)).Message);

        // More than max bits: the 11th group of bitvar(3) holds bits 30 to 32, and 32 is the first which is not allowed (0b100)
        var writer = new WireWriter();
        writer.BeginBits();
        for (var i = 0; i < 10; i++) writer.WriteBits(0b1000, 4);
        writer.WriteBits(0b0100, 4);
        writer.EndBits(0, false);
        var reader = new WireReader(writer.ToArray());
        reader.BeginBits();
        Assert.Contains("VarInt is too long", Assert.Throws<DecodeException>(() => reader.ReadBitVar(3, 32, out _)).Message);

        // max 3 with group 3: a group sequence of two is too long
        reader = new WireReader(Hex.Parse("88 00"));
        reader.BeginBits();
        Assert.Contains("VarInt is too long", Assert.Throws<DecodeException>(() => reader.ReadBitVar(3, 3, out _)).Message);
    }

    [Fact]
    public void ABitVarAtItsLimitIsAccepted()
    {
        var writer = new WireWriter();
        writer.BeginBits();
        writer.WriteBitVar(uint.MaxValue, 3, 32);
        writer.WriteBitVar(0x7FFFFFFF, 3, 31);
        writer.EndBits(0, false);
        var reader = new WireReader(writer.ToArray());
        reader.BeginBits();
        Assert.Equal((ulong)uint.MaxValue, reader.ReadBitVar(3, 32, out _));
        Assert.Equal(0x7FFFFFFFUL, reader.ReadBitVar(3, 31, out _));
    }

    [Fact]
    public void ABitVarWhichExceedsItsMaxCannotBeWritten()
    {
        var writer = new WireWriter();
        writer.BeginBits();
        Assert.Throws<EncodeException>(() => writer.WriteBitVar(1UL << 32, 3, 32));
        Assert.Throws<EncodeException>(() => writer.WriteBitVar(16UL, 3, 4));
        Assert.Throws<EncodeException>(() => writer.WriteBitVar(-1m, 3, 32));
        Assert.Throws<EncodeException>(() => writer.WriteBitVar(-1000000m, 7, 64));
        Assert.Throws<EncodeException>(() => writer.WriteBitVar(1.5m, 3, 32));
        Assert.Throws<EncodeException>(() => writer.WriteBitVar(18446744073709551616m, 3, 64));
        // Nothing was written by the failed calls
        Assert.Equal(0, writer.Length);
        writer.WriteBitVar(15m, 3, 4);
        Assert.Equal(1, writer.Length);
    }

    [Theory]
    [InlineData(0, 32)]
    [InlineData(8, 32)]
    [InlineData(-1, 32)]
    [InlineData(3, 0)]
    [InlineData(3, 65)]
    public void BitVarParametersAreChecked(int group, int maxBits)
    {
        var writer = new WireWriter();
        writer.BeginBits();
        Assert.Throws<ArgumentOutOfRangeException>(() => writer.WriteBitVar(1UL, group, maxBits));
        var reader = new WireReader(new byte[8]);
        reader.BeginBits();
        Assert.Throws<ArgumentOutOfRangeException>(() => reader.ReadBitVar(group, maxBits, out _));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(65)]
    public void BitCountsAreChecked(int count)
    {
        var writer = new WireWriter();
        writer.BeginBits();
        Assert.Throws<ArgumentOutOfRangeException>(() => writer.WriteBits(0, count));
        var reader = new WireReader(new byte[16]);
        reader.BeginBits();
        Assert.Throws<ArgumentOutOfRangeException>(() => reader.ReadBits(count));
    }

    [Fact]
    public void AValueWhichDoesNotFitItsBitsCannotBeWritten()
    {
        var writer = new WireWriter();
        writer.BeginBits();
        Assert.Throws<EncodeException>(() => writer.WriteBits(8, 3));
        Assert.Throws<EncodeException>(() => writer.WriteBits(1, 0));
        Assert.Equal(0, writer.Length);
        writer.WriteBits(7, 3);
        Assert.Equal(1, writer.Length);
    }

    // ---- guards

    [Fact]
    public void BytesCannotBeReadInBitMode()
    {
        var reader = new WireReader(new byte[8]);
        reader.BeginBits();
        Assert.Throws<InvalidOperationException>(() => reader.ReadByte());
        Assert.Throws<InvalidOperationException>(() => reader.Take(1));
        Assert.Throws<InvalidOperationException>(() => reader.ReadVarUInt(32));
        Assert.Throws<InvalidOperationException>(() => reader.ReadInteger(PrimitiveKind.U8, Endian.Little));
        Assert.Throws<InvalidOperationException>(() => reader.Position = 0);
        // Not even when the position is on a byte boundary (and not after reading bits either)
        reader.ReadBits(3);
        Assert.Throws<InvalidOperationException>(() => reader.ReadByte());
        reader.EndBits(0, false);
        Assert.Equal(1, reader.Position);
        reader.Position = 0;
        Assert.Equal(0, reader.ReadByte());
    }

    [Fact]
    public void BytesCannotBeWrittenInBitMode()
    {
        var writer = new WireWriter();
        writer.BeginBits();
        Assert.Throws<InvalidOperationException>(() => writer.WriteByte(1));
        Assert.Throws<InvalidOperationException>(() => writer.WriteBytes([1, 2]));
        Assert.Throws<InvalidOperationException>(() => writer.WriteVarUInt(1));
        Assert.Throws<InvalidOperationException>(() => writer.WriteInteger(PrimitiveKind.U8, Endian.Little, 1));
        writer.WriteBits(1, 1);
        Assert.Throws<InvalidOperationException>(() => writer.WriteByte(1));
        Assert.Equal(1, writer.Length);
        writer.EndBits(0, false);
        writer.WriteByte(2);
        Assert.Equal("8002", Hex.Format(writer.Written));
    }

    [Fact]
    public void BitModeMustBeEnteredOnceAndLeft()
    {
        var reader = new WireReader(new byte[4]);
        Assert.Throws<InvalidOperationException>(() => reader.ReadBits(1));
        Assert.Throws<InvalidOperationException>(() => reader.ReadBit());
        Assert.Throws<InvalidOperationException>(() => reader.ReadBitVar(3, 32, out _));
        Assert.Throws<InvalidOperationException>(() => reader.EndBits(0, false));
        reader.BeginBits();
        Assert.Throws<InvalidOperationException>(() => reader.BeginBits());
        reader.EndBits(0, false);

        var writer = new WireWriter();
        Assert.Throws<InvalidOperationException>(() => writer.WriteBits(0, 0));
        Assert.Throws<InvalidOperationException>(() => writer.WriteBit(true));
        Assert.Throws<InvalidOperationException>(() => writer.WriteBitVar(1UL, 3, 32));
        Assert.Throws<InvalidOperationException>(() => writer.EndBits(0, false));
        writer.BeginBits();
        Assert.Throws<InvalidOperationException>(() => writer.BeginBits());
        writer.EndBits(0, false);
    }

    [Fact]
    public void RunningOutOfBitsIsADecodeError()
    {
        var reader = new WireReader([0xFF]);
        reader.BeginBits();
        Assert.Equal(8, reader.BitsRemaining);
        Assert.Equal(0x1FUL, reader.ReadBits(5));
        // The failed read consumes nothing
        Assert.Throws<DecodeException>(() => reader.ReadBits(4));
        Assert.Equal(5, reader.BitPosition);
        Assert.Equal(3, reader.BitsRemaining);
        Assert.Equal(7UL, reader.ReadBits(3));
        Assert.Throws<DecodeException>(() => reader.ReadBit());
        var short8 = new WireReader([0x80]);
        short8.BeginBits();
        Assert.Throws<DecodeException>(() => short8.ReadBits(9));
        var varint = new WireReader([0xF0]);
        varint.BeginBits();
        Assert.Throws<DecodeException>(() => varint.ReadBitVar(7, 32, out _));
    }

    [Fact]
    public void LimitsApplyToBits()
    {
        var reader = new WireReader([0xFF, 0xFF, 0xFF]);
        reader.PushLimit(1);
        reader.BeginBits();
        Assert.Equal(8, reader.BitsRemaining);
        Assert.Equal(0xFFUL, reader.ReadBits(8));
        Assert.Throws<DecodeException>(() => reader.ReadBits(1));
        Assert.Throws<DecodeException>(() => reader.EndBits(Pad, true));
        reader.PopLimit();

        reader = new WireReader([0xFF, 0xFF]);
        reader.PushLimit(1);
        reader.BeginBits();
        reader.ReadBits(8);
        Assert.Equal((0, 0UL, 0UL), reader.EndBits(Pad, false));
    }

    [Fact]
    public void TheCurrentByteIsPartOfTheWrittenBytesFromItsFirstBit()
    {
        var writer = new WireWriter();
        writer.WriteByte(0xAA);
        writer.BeginBits();
        Assert.Equal(1, writer.Length);
        writer.WriteBits(0, 0);
        Assert.Equal(1, writer.Length);
        writer.WriteBit(true);
        Assert.Equal(2, writer.Length);
        Assert.Equal("aa80", Hex.Format(writer.Written));
        writer.WriteBits(0b0000000, 7);
        Assert.Equal(2, writer.Length);
        writer.WriteBits(0b11, 2);
        Assert.Equal(3, writer.Length);
        Assert.Equal("aa80c0", Hex.Format(writer.Written));
        Assert.Equal(1 * 8 + 8 + 2, writer.BitPosition);
        // The padding of the last 6 bits is 101101 (the start of B4), so c0 becomes ed
        Assert.Equal(6, writer.EndBits(Pad, false));
        Assert.Equal("aa80ed", Hex.Format(writer.Written));
        Assert.Equal(24, writer.BitPosition);
    }

    [Fact]
    public void ABufferWhichHasToGrowKeepsTheBits()
    {
        var writer = new WireWriter();
        writer.BeginBits();
        for (var i = 0; i < 5000; i++) writer.WriteBits((ulong)i & 0x1FF, 9);
        writer.EndBits(0, false);
        var reader = new WireReader(writer.ToArray());
        reader.BeginBits();
        for (var i = 0; i < 5000; i++) Assert.Equal((ulong)i & 0x1FF, reader.ReadBits(9));
    }

    [Fact]
    public void BytesAroundARegionKeepTheirPlace()
    {
        var writer = new WireWriter();
        writer.WriteInteger(PrimitiveKind.U16, Endian.Big, 0x1234);
        writer.BeginBits();
        writer.WriteBits(0x15, 5);
        writer.EndBits(Pad, true);
        writer.WriteByte(0x99);
        Assert.Equal("1234ad99", Hex.Format(writer.Written));
        var reader = new WireReader(writer.ToArray());
        Assert.Equal(0x1234, (int)reader.ReadInteger(PrimitiveKind.U16, Endian.Big));
        reader.BeginBits();
        Assert.Equal(0x15UL, reader.ReadBits(5));
        var (bits, got, expected) = reader.EndBits(Pad, true);
        Assert.Equal((3, expected), (bits, got));
        Assert.Equal(0x99, reader.ReadByte());
        Assert.Equal(0, reader.Remaining);
    }
}
