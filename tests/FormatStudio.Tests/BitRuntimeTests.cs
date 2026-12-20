using System.Buffers;
using FormatStudio.Runtime;

namespace FormatStudio.Tests;

/// <summary>
/// The C# runtime's bit reader and writer (<see cref="FormatBitReader"/>, <see cref="FormatBitWriter"/> over spans,
/// <see cref="FormatStreamBitReader"/>, <see cref="FormatStreamBitWriter"/> over streams): the layout against a naive list of bits
/// (random operation sequences, the same model as <see cref="WireBitTests"/>) and the guards.
/// </summary>
public class BitRuntimeTests
{
    private const byte Pad = 0xB4;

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

    private enum OpKind { Bits, Bit, Signed, BitVar }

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
                {
                    var count = random.Next(0, 65);
                    ops.Add(new Op(OpKind.Bits, Bounded(random, count), count));
                    break;
                }
                case 2:
                {
                    var count = random.Next(1, 65);
                    ops.Add(new Op(OpKind.Signed, Bounded(random, count), count));
                    break;
                }
                default:
                {
                    var group = random.Next(1, 8);
                    var maxBits = random.Next(group, 65);
                    ops.Add(new Op(OpKind.BitVar, Bounded(random, maxBits), 0, group, maxBits));
                    break;
                }
            }
        }

        return ops;
    }

    private static List<bool> Model(List<Op> ops, byte fill, bool always)
    {
        var bits = new List<bool>();
        foreach (var op in ops)
        {
            switch (op.Kind)
            {
                case OpKind.BitVar:
                    ModelBitVar(bits, op.Value, op.Group);
                    break;
                default:
                    ModelBits(bits, op.Value, op.Count);
                    break;
            }
        }

        ModelPadding(bits, fill, always);
        return bits;
    }

    private static long SignedOf(ulong raw, int count) => count == 64 ? unchecked((long)raw) : unchecked((long)(raw << (64 - count))) >> (64 - count);

    // ---- span

    private static byte[] WriteSpan(List<Op> ops, byte fill, bool always)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new FormatWriter(buffer);
        writer.WriteU8(0x5A);
        var bits = new FormatBitWriter(ref writer);
        foreach (var op in ops)
        {
            switch (op.Kind)
            {
                case OpKind.Bit:
                    bits.WriteBit(op.Value != 0);
                    break;
                case OpKind.Bits:
                    bits.WriteBits(op.Value, op.Count);
                    break;
                case OpKind.Signed:
                    bits.WriteSignedBits(SignedOf(op.Value, op.Count), op.Count);
                    break;
                default:
                    bits.WriteBitVar(op.Value, op.Group, op.MaxBits);
                    break;
            }
        }

        var took = bits.Finish(fill, always);
        writer.AddWritten(took);
        writer.WriteU8(0xA5);
        Assert.Equal(took + 2, writer.Written);
        return buffer.WrittenSpan.ToArray();
    }

    private static void ReadSpan(byte[] bytes, List<Op> ops, byte fill, bool always, bool strict)
    {
        var reader = new FormatReader(bytes);
        Assert.Equal(0x5A, reader.ReadU8());
        var bits = new FormatBitReader(ref reader);
        foreach (var op in ops)
        {
            switch (op.Kind)
            {
                case OpKind.Bit:
                    Assert.Equal(op.Value != 0, bits.ReadBit());
                    break;
                case OpKind.Bits:
                    Assert.Equal(op.Value, bits.ReadBits(op.Count));
                    break;
                case OpKind.Signed:
                    Assert.Equal(SignedOf(op.Value, op.Count), bits.ReadSignedBits(op.Count));
                    break;
                default:
                    Assert.Equal(op.Value, bits.ReadBitVar(op.Group, op.MaxBits));
                    break;
            }
        }

        reader.Skip(bits.Finish(fill, always, strict));
        // The byte reader is right after the region.
        Assert.Equal(0xA5, reader.ReadU8());
        Assert.Equal(0, reader.Remaining);
    }

    // ---- stream

    private static byte[] WriteStream(List<Op> ops, byte fill, bool always)
    {
        var memory = new MemoryStream();
        var writer = new FormatStreamWriter(memory);
        writer.WriteU8(0x5A);
        var bits = new FormatStreamBitWriter(writer);
        foreach (var op in ops)
        {
            switch (op.Kind)
            {
                case OpKind.Bit:
                    bits.WriteBit(op.Value != 0);
                    break;
                case OpKind.Bits:
                    bits.WriteBits(op.Value, op.Count);
                    break;
                case OpKind.Signed:
                    bits.WriteSignedBits(SignedOf(op.Value, op.Count), op.Count);
                    break;
                default:
                    bits.WriteBitVar(op.Value, op.Group, op.MaxBits);
                    break;
            }
        }

        bits.Finish(fill, always);
        writer.WriteU8(0xA5);
        return memory.ToArray();
    }

    private static void ReadStream(byte[] bytes, List<Op> ops, byte fill, bool always, bool strict, long? length)
    {
        var reader = new FormatStreamReader(new MemoryStream(bytes), length);
        Assert.Equal(0x5A, reader.ReadU8());
        var bits = new FormatStreamBitReader(reader);
        foreach (var op in ops)
        {
            switch (op.Kind)
            {
                case OpKind.Bit:
                    Assert.Equal(op.Value != 0, bits.ReadBit());
                    break;
                case OpKind.Bits:
                    Assert.Equal(op.Value, bits.ReadBits(op.Count));
                    break;
                case OpKind.Signed:
                    Assert.Equal(SignedOf(op.Value, op.Count), bits.ReadSignedBits(op.Count));
                    break;
                default:
                    Assert.Equal(op.Value, bits.ReadBitVar(op.Group, op.MaxBits));
                    break;
            }
        }

        bits.Finish(fill, always, strict);
        Assert.Equal(0xA5, reader.ReadU8());
        Assert.True(reader.AtEnd);
    }

    [Fact]
    public void RandomOperationsLayOutLikeTheNaiveModelAndReadBack()
    {
        var random = new Random(20260720);
        for (var i = 0; i < 1500; i++)
        {
            var ops = RandomOps(random);
            var fill = random.Next(3) == 0 ? (byte)0 : Pad;
            var always = random.Next(2) == 0;
            var expected = new byte[] { 0x5A }.Concat(ModelBytes(Model(ops, fill, always))).Append((byte)0xA5).ToArray();
            var span = WriteSpan(ops, fill, always);
            Assert.True(expected.AsSpan().SequenceEqual(span), $"#{i} span: {Convert.ToHexString(span)} but the model has {Convert.ToHexString(expected)}");
            var stream = WriteStream(ops, fill, always);
            Assert.True(expected.AsSpan().SequenceEqual(stream), $"#{i} stream: {Convert.ToHexString(stream)} but the model has {Convert.ToHexString(expected)}");
            ReadSpan(expected, ops, fill, always, strict: true);
            // A stream of known length, and one of unknown length (like a network stream): the reader never reads ahead.
            ReadStream(expected, ops, fill, always, strict: true, length: null);
            ReadStream(expected, ops, fill, always, strict: true, length: -1);
        }
    }

    [Fact]
    public void TheMccsBitStreamVectors()
    {
        // B3: uint 8 = 0xFF, padding of a whole byte; B4: bitvar(3) 5; B11: uint 3 = 5, bit 1, uint 10 = 0x2A5, bitvar(3) 5.
        foreach (var (hex, ops) in new (string, Op[])[]
                 {
                     ("FFB4", [new Op(OpKind.Bits, 0xFF, 8)]),
                     ("5B", [new Op(OpKind.BitVar, 5, 0, 3, 32)]),
                     ("BA956D", [new Op(OpKind.Bits, 5, 3), new Op(OpKind.Bit, 1, 1), new Op(OpKind.Bits, 0x2A5, 10), new Op(OpKind.BitVar, 5, 0, 3, 32)]),
                     ("B4", []),
                 })
        {
            var expected = Convert.FromHexString(hex);
            var bytes = WriteSpan([.. ops], Pad, true);
            Assert.Equal(expected, bytes[1..^1]);
            Assert.Equal(expected, WriteStream([.. ops], Pad, true)[1..^1]);
        }
    }

    [Fact]
    public void WritingAValueThatDoesNotFitIsAnError()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new FormatWriter(buffer);
        var bits = new FormatBitWriter(ref writer);
        Assert.Throws<FormatDataException>(() => { var w = new FormatWriter(new ArrayBufferWriter<byte>()); var b = new FormatBitWriter(ref w); b.WriteBits(8, 3); });
        Assert.Throws<FormatDataException>(() => { var w = new FormatWriter(new ArrayBufferWriter<byte>()); var b = new FormatBitWriter(ref w); b.WriteBits(0, 65); });
        Assert.Throws<FormatDataException>(() => { var w = new FormatWriter(new ArrayBufferWriter<byte>()); var b = new FormatBitWriter(ref w); b.WriteSignedBits(4, 3); });
        Assert.Throws<FormatDataException>(() => { var w = new FormatWriter(new ArrayBufferWriter<byte>()); var b = new FormatBitWriter(ref w); b.WriteSignedBits(-5, 3); });
        Assert.Throws<FormatDataException>(() => { var w = new FormatWriter(new ArrayBufferWriter<byte>()); var b = new FormatBitWriter(ref w); b.WriteSignedBits(0, 0); });
        Assert.Throws<FormatDataException>(() => { var w = new FormatWriter(new ArrayBufferWriter<byte>()); var b = new FormatBitWriter(ref w); b.WriteBitVar(256, 3, 8); });
        // The edges do fit.
        bits.WriteSignedBits(3, 3);
        bits.WriteSignedBits(-4, 3);
        bits.WriteBitVar(255, 3, 8);
        bits.WriteBits(ulong.MaxValue, 64);
        bits.WriteBits(0, 0);
        Assert.Equal(3 + 3 + 3 * 4 + 64, bits.Written);
        var stream = new FormatStreamBitWriter(new FormatStreamWriter(new MemoryStream()));
        Assert.Throws<FormatDataException>(() => stream.WriteBits(8, 3));
        Assert.Throws<FormatDataException>(() => stream.WriteBitVar(256, 3, 8));
        Assert.Throws<FormatDataException>(() => stream.WriteSignedBits(4, 3));
    }

    [Fact]
    public void ReadingGuards()
    {
        // 0xFF: eight one bits.
        var data = new byte[] { 0xFF };
        Assert.Throws<FormatDataException>(() => { var r = new FormatReader(data); var b = new FormatBitReader(ref r); b.ReadBits(65); });
        Assert.Throws<FormatDataException>(() => { var r = new FormatReader(data); var b = new FormatBitReader(ref r); b.ReadSignedBits(0); });
        // Past the end of the data in the middle of a value.
        Assert.Throws<FormatDataException>(() => { var r = new FormatReader(data); var b = new FormatBitReader(ref r); b.ReadBits(9); });
        Assert.Throws<FormatDataException>(() => { var r = new FormatReader(data); var b = new FormatBitReader(ref r); b.ReadBits(8); b.ReadBit(); });
        Assert.Throws<FormatDataException>(() => new FormatStreamBitReader(new FormatStreamReader(new MemoryStream(data), -1)).ReadBits(9));
        Assert.Throws<FormatDataException>(() => new FormatStreamBitReader(new FormatStreamReader(data)).ReadBits(9));
        // A bitvar of ones never ends: more groups than the bits allow.
        Assert.Throws<FormatDataException>(() => { var r = new FormatReader([0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF]); var b = new FormatBitReader(ref r); b.ReadBitVar(3, 8); });
        // A value with more bits than the type has (bitvar(3, max 4): the second group has 3 data bits above the 4 allowed).
        Assert.Throws<FormatDataException>(() => { var r = new FormatReader([0b1_000_0_111, 0]); var b = new FormatBitReader(ref r); b.ReadBitVar(3, 4); });
        // A zero group after the first is accepted: 1 000 0 000 is 0 written long.
        var reader = new FormatReader([0b1_000_0_000, 0]);
        var bits = new FormatBitReader(ref reader);
        Assert.Equal(0UL, bits.ReadBitVar(3, 32));
        // Counts: negative, over the maximum, and over the limit of bits.
        foreach (var (count, max) in new[] { (-1L, int.MaxValue), (11L, 10), (bits.MaxCount + 1L, int.MaxValue) })
        {
            var failed = false;
            try { bits.CheckCount(count, 0, max); }
            catch (FormatDataException) { failed = true; }
            Assert.True(failed, $"{count} of at most {max}");
        }

        Assert.Equal(5, bits.CheckCount(5, 0));
        Assert.Equal(1 << 24, reader.MaxCount);
    }

    [Theory]
    [InlineData(0xB4, true)]
    [InlineData(0xB4, false)]
    [InlineData(0x00, true)]
    public void ThePaddingIsReadAndCheckedLikeTheSimulator(int fill, bool always)
    {
        // 3 bits, then 5 bits of padding (the leading bits of the fill pattern).
        var good = new byte[] { (byte)(0b101_00000 | ((fill & 0xFF) >> 3)) };
        var bad = new byte[] { (byte)(good[0] ^ 0x01) };
        var reader = new FormatReader(good);
        var bits = new FormatBitReader(ref reader);
        bits.ReadBits(3);
        Assert.Equal(1, bits.Finish((byte)fill, always, strict: true));
        reader = new FormatReader(bad);
        bits = new FormatBitReader(ref reader);
        bits.ReadBits(3);
        var message = "";
        try { bits.Finish((byte)fill, always, strict: true); }
        catch (FormatDataException e) { message = e.Message; }
        Assert.StartsWith("Invalid padding at bit 3", message, StringComparison.Ordinal);
        // Not strict: accepted.
        reader = new FormatReader(bad);
        bits = new FormatBitReader(ref reader);
        bits.ReadBits(3);
        Assert.Equal(1, bits.Finish((byte)fill, always, strict: false));
        // The stream reader gives the same message.
        var stream = new FormatStreamBitReader(new FormatStreamReader(bad));
        stream.ReadBits(3);
        Assert.Equal(message, Assert.Throws<FormatDataException>(() => stream.Finish((byte)fill, always, strict: true)).Message);
    }

    [Fact]
    public void AnAlignedEndTakesAPaddingByteOnlyWithAlways()
    {
        var reader = new FormatReader([0xAB, 0xB4, 0x77]);
        var bits = new FormatBitReader(ref reader);
        Assert.Equal(0xABUL, bits.ReadBits(8));
        Assert.Equal(1, bits.Finish(0xB4, always: false, strict: true));
        reader = new FormatReader([0xAB, 0xB4, 0x77]);
        bits = new FormatBitReader(ref reader);
        bits.ReadBits(8);
        Assert.Equal(2, bits.Finish(0xB4, always: true, strict: true));
        // Always without a byte left is the usual end-of-data error.
        reader = new FormatReader([0xAB]);
        bits = new FormatBitReader(ref reader);
        bits.ReadBits(8);
        Assert.Throws<FormatDataException>(() => { var r = new FormatReader([0xAB]); var b = new FormatBitReader(ref r); b.ReadBits(8); b.Finish(0xB4, always: true, strict: true); });
    }

    [Fact]
    public void ABitWriterOverACopyCountsItsBytesInTheOriginalWriter()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new FormatWriter(buffer);
        writer.WriteU16BE(0x1234);
        var bits = new FormatBitWriter(ref writer);
        bits.WriteBits(0b1011, 4);
        Assert.Equal(4, bits.Written);
        // The original is not moved until the region ends.
        Assert.Equal(2, writer.Written);
        writer.AddWritten(bits.Finish(Pad, always: true));
        Assert.Equal(3, writer.Written);
        Assert.Equal(new byte[] { 0x12, 0x34, 0xBB }, buffer.WrittenSpan.ToArray());
    }
}
