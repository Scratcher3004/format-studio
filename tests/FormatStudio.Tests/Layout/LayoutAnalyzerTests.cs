using FormatStudio.Layout;
using FormatStudio.Natives;
using FormatStudio.Model;
using FormatStudio.Projects;
using static FormatStudio.Tests.Layout.LayoutKit;

namespace FormatStudio.Tests.Layout;

/// <summary>The sizes and offsets the layout analyzer derives, construct by construct.</summary>
public class LayoutAnalyzerTests
{
    private const string Mode = "enum: Mode\ntype: u8\nvalues: {a: 0, b: 1}\n";
    private const string DefaultEnum = "enum: Wide\nvalues: {a: 0}\n";
    private const string Flags = "bitfield: Flags\ntype: u16\nfields: [{a: 3}, {b: 5}]\n";
    private const string Id = "alias: Id\ntype: u40\n";
    private const string Pair = "struct: Pair\nfields:\n  - {name: x, type: i32}\n  - {name: y, type: i16}\n";

    [Theory]
    [InlineData("u8", "1")]
    [InlineData("bool", "1")]
    [InlineData("i16", "2")]
    [InlineData("u24", "3")]
    [InlineData("i40", "5")]
    [InlineData("f16", "2")]
    [InlineData("f64", "8")]
    [InlineData("uuid", "16")]
    [InlineData("varuint32", "1..5")]
    [InlineData("varint32", "1..5")]
    [InlineData("zigzag32", "1..5")]
    [InlineData("varuint64", "1..10")]
    [InlineData("varint64", "1..10")]
    [InlineData("zigzag64", "1..10")]
    [InlineData("{fixed: i32, fraction: 5}", "4")]
    public void PrimitivesHaveTheirWireSize(string type, string expected) => Assert.Equal(expected, SizeOfField(type));

    [Theory]
    [InlineData("Mode", "1")]
    [InlineData("Wide", "1..5")]
    [InlineData("{type: Mode, as: u16}", "2")]
    [InlineData("{type: Wide, as: i64}", "8")]
    [InlineData("Flags", "2")]
    [InlineData("Id", "5")]
    [InlineData("Pair", "6")]
    [InlineData("\"Pair[3]\"", "18")]
    public void NamedTypesAreAsBigAsWhatTheyAre(string type, string expected) =>
        Assert.Equal(expected, SizeOfField(type, Mode, DefaultEnum, Flags, Id, Pair));

    [Theory]
    [InlineData("\"bytes[4]\"", "4")]
    [InlineData("\"bytes[count]\"", "count")]
    [InlineData("bytes", "1+")]
    [InlineData("\"bytes[u8]\"", "1+")]
    [InlineData("\"bytes[eof]\"", "0+")]
    [InlineData("\"bytes[zero]\"", "1+")]
    [InlineData("\"u16[4]\"", "8")]
    [InlineData("\"u16[0]\"", "0")]
    [InlineData("\"varint32[3]\"", "3..15")]
    [InlineData("\"u16[count]\"", "count * 2")]
    [InlineData("\"u8[count]\"", "count")]
    [InlineData("\"u8[count + 1]\"", "count + 1")]
    [InlineData("\"u16[n + 1]\"", "(n + 1) * 2")]
    [InlineData("\"varint32[count]\"", "0+")]
    [InlineData("\"u16[]\"", "1+")]
    [InlineData("\"u16[u8]\"", "1+")]
    [InlineData("\"u16[eof]\"", "0+")]
    [InlineData("\"u16[3][2]\"", "12")]
    [InlineData("{map: {key: u8, value: u16}, length: 3}", "9")]
    [InlineData("{map: {key: u8, value: u16}}", "1+")]
    public void BytesAndArraysCountTheirElements(string type, string expected) => Assert.Equal(expected, SizeOfField(type));

    [Theory]
    [InlineData("\"u16?\"", "1..3")]
    [InlineData("\"varint32?\"", "1..6")]
    [InlineData("\"string?\"", "1+")]
    [InlineData("\"Pair?\"", "1..7")]
    public void OptionalValuesHaveAPresenceByte(string type, string expected) => Assert.Equal(expected, SizeOfField(type, Pair));

    [Theory]
    [InlineData("{sized: u16, length: 8}", "8")]
    [InlineData("{sized: u16, length: len}", "len")]
    [InlineData("{sized: u16, length: u8}", "1+")]
    [InlineData("{sized: u16, length: varint32}", "1+")]
    [InlineData("{sized: u16, length: eof}", "0+")]
    public void SizedRegionsAreAsBigAsTheirLength(string type, string expected) => Assert.Equal(expected, SizeOfField(type));

    [Theory]
    [InlineData("string", "1+")]
    [InlineData("{string: ascii, length: 16}", "16")]
    [InlineData("{string: utf8, length: varint32, max: 32767}", "1..98304")]
    [InlineData("{string: ascii, length: u8, max: 7}", "1..8")]
    [InlineData("{string: utf16le, length: u8, max: 5}", "1..11")]
    [InlineData("{string: mutf8, length: u16, max: 10}", "2..32")]
    [InlineData("{string: latin1, length: varint32, max: 127}", "1..128")]
    [InlineData("{string: utf8, length: varint32, max: 100}", "1..302")]
    [InlineData("{string: ascii, length: zero}", "1+")]
    [InlineData("{string: ascii, length: zero, max: 4}", "1..5")]
    [InlineData("{string: ascii, length: 8, pad: zero}", "8")]
    [InlineData("{string: ascii, length: 8, pad: terminated}", "8")]
    [InlineData("{string: ascii, length: n}", "n")]
    [InlineData("{string: ascii, length: eof}", "0+")]
    public void StringsHaveALengthPrefixOrAFixedSize(string type, string expected) => Assert.Equal(expected, SizeOfField(type));

    [Fact]
    public void ALengthExpressionIsSymbolicWithBounds()
    {
        var project = WithField("{string: ascii, length: n, max: 4}");
        var size = LayoutOf(project, "T").Rows[0].Size;
        Assert.Equal(new SizeRange(0, 4, "n"), size);
        Assert.False(size.IsExact);
        Assert.Equal("0..4", size.PlainText());
    }

    [Fact]
    public void ThePrefixOfAShortStringIsShort()
    {
        // 127 bytes fit one byte of a LEB128 length, 128 need two.
        Assert.Equal("1..128", SizeOfField("{string: ascii, length: varint32, max: 127}"));
        Assert.Equal("1..130", SizeOfField("{string: ascii, length: varint32, max: 128}"));
    }

    [Theory]
    [InlineData("{bits: {uint: 3}}", "1")]
    [InlineData("{bits: {array: bit, length: 8}}", "1")]
    [InlineData("{bits: {array: bit, length: 8}, always: true}", "2")]
    [InlineData("{bits: {array: bit, length: 7}, always: true}", "1")]
    [InlineData("{bits: {array: bit, length: 9}}", "2")]
    [InlineData("{bits: {bitvar: 3}}", "1..6")]
    [InlineData("{bits: {bitvar: 3}, always: true}", "1..6")]
    [InlineData("{bits: {bitvar: 1, max: 20}}", "1..5")]
    [InlineData("{bits: {uint: 12}}", "2")]
    public void BitRegionsRoundUpToWholeBytes(string type, string expected) => Assert.Equal(expected, SizeOfField(type));

    [Fact]
    public void BitTypesAreCountedInBits()
    {
        var project = Project(
            "struct: Node\nparams: {width: u8}\nfields:\n  - {name: marker, type: {uint: 2}}\n  - {name: count, type: {bitvar: 3}, if: \"marker < 2\"}\n" +
            "  - {name: flag, type: bit}\n  - {name: indices, type: {array: {uint: width}, length: count}}\n  - {name: signed, type: {int: width}}\n" +
            "  - {name: biased, type: {uint: 3, excess: 4}}\n");
        var layout = LayoutOf(project, "Node");
        Assert.Equal(LayoutUnit.Bits, layout.Unit);
        Assert.Equal(["2", "4..44", "1", "count * width", "width", "3"], layout.Rows.Select(r => r.Size.Text()));
        Assert.Equal("1..64", layout.Rows[4].Size.PlainText());
        Assert.Equal([0L, 2L], layout.Rows.Take(2).Select(r => r.Offset!.Value));
        Assert.True(layout.Rows[1].Conditional);
        Assert.Null(layout.Rows[2].Offset);
        // The rows after the conditional count have nothing to count from.
        Assert.Null(layout.Rows[2].After);
        Assert.Null(layout.Rows[3].After);
        // 2 + (0..44) + 1 + 0+ + 1..64 + 3
        Assert.Equal(new SizeRange(2 + 0 + 1 + 0 + 1 + 3, null), layout.Total);
    }

    [Fact]
    public void ABitVariantHasATagAndCasesInBits()
    {
        var project = Project(
            "variant: Node\ntag: {uint: 2}\ncases:\n  - {name: run, tag: 0, type: Run}\n  - {name: single, tag: 1, type: {uint: 5}}\n  - {name: nothing, tag: 2}\n",
            "struct: Run\nfields:\n  - {name: count, type: {bitvar: 3}}\n  - {name: value, type: {uint: 4}}\n");
        var layout = new LayoutAnalyzer(project).Of((VariantDef)project.Find("Node")!);
        Assert.Equal(LayoutUnit.Bits, layout.Unit);
        Assert.Equal(SizeRange.Exact(2), layout.TagSize);
        Assert.Equal(["8..48", "5", "0"], layout.Cases.Select(c => c.Size.Text()));
        Assert.Equal("2..50", layout.Total.Text());
    }

    [Fact]
    public void AVariantWithAnInternalTagCountsTheTag()
    {
        var project = Project("variant: V\ntag: u8\ncases:\n  - {name: a, tag: 0, type: u8}\n  - {name: b, tag: 1, type: u32}\n  - {name: c, tag: 2}\n");
        var layout = new LayoutAnalyzer(project).Of((VariantDef)project.Find("V")!);
        Assert.Equal("1..5", layout.Total.Text());
        Assert.Equal(SizeRange.Exact(1), layout.TagSize);
        Assert.Equal(["1", "4", "0"], layout.Cases.Select(c => c.Size.Text()));
    }

    [Fact]
    public void AVariantWithAnExternalTagCountsOnlyTheCasesAndKnowsItsUsers()
    {
        var project = Project(
            "variant: Body\ncases:\n  - {name: a, tag: 0, type: u8}\n  - {name: b, tag: 1, type: u32}\n",
            "struct: Zed\nfields:\n  - {name: k, type: u8}\n  - {name: body, type: Body, tag: k}\n",
            "struct: Alpha\nfields:\n  - {name: kind, type: u8}\n  - {name: first, type: Body, tag: kind}\n  - {name: later, type: Body, tag: \"kind + 1\"}\n  - {name: other, type: u8}\n");
        var layout = new LayoutAnalyzer(project).Of((VariantDef)project.Find("Body")!);
        Assert.Null(layout.TagSize);
        Assert.Equal("1..4", layout.Total.Text());
        Assert.Equal(["Alpha.first=kind", "Alpha.later=kind + 1", "Zed.body=k"], layout.UsedBy.Select(u => $"{u.Owner.Name}.{u.Field.Name}={u.Tag}"));
    }

    [Fact]
    public void AVariantWithoutCasesIsEmpty()
    {
        var project = Project("variant: V\ntag: u8\ncases: []\n");
        Assert.Equal("1", new LayoutAnalyzer(project).Of((VariantDef)project.Find("V")!).Total.Text());
    }

    [Fact]
    public void NativeTypesTakeAtLeastTheirMinimum()
    {
        var project = Project(Endian.Big, NativeTypes.BuiltIn.With(new ThreeBytes()), "struct: T\nfields:\n  - {name: f, type: threebytes}\n  - {name: g, type: u8}\n");
        var layout = LayoutOf(project, "T");
        Assert.Equal("3+", layout.Rows[0].Size.Text());
        Assert.Equal("4+", layout.Total.Text());
        Assert.Null(layout.Rows[1].Offset);
    }

    [Fact]
    public void OffsetsAreExactWhileEveryRowBeforeIsThereAndSizedTheSame()
    {
        var project = Project("struct: S\nfields:\n  - {name: a, type: u8}\n  - {name: b, type: u32}\n  - {name: c, type: u16}\n  - {name: d, type: Pair}\n", Pair);
        var layout = LayoutOf(project, "S");
        Assert.Equal([0L, 1L, 5L, 7L], layout.Rows.Select(r => r.Offset!.Value));
        Assert.Equal(SizeRange.Exact(13), layout.Total);
        Assert.True(layout.Total.IsExact);
    }

    [Fact]
    public void ARowWithAConditionKeepsItsOffsetButMovesTheOnesAfterIt()
    {
        var project = Project("struct: S\nfields:\n  - {name: a, type: u8}\n  - {name: b, type: u8, if: \"a == 1\"}\n  - {name: c, type: u8}\n  - {name: d, type: u16}\n  - {name: e, type: varint32}\n  - {name: f, type: u8}\n");
        var layout = LayoutOf(project, "S");
        Assert.Equal([0L, 1L], layout.Rows.Take(2).Select(r => r.Offset!.Value));
        Assert.True(layout.Rows[1].Conditional);
        Assert.Equal("a == 1", layout.Rows[1].If);
        Assert.Equal(SizeRange.Exact(1), layout.Rows[1].Size);
        Assert.All(layout.Rows.Skip(2), row => Assert.Null(row.Offset));
        // b may be missing, so nothing can be counted from it; e is always there.
        Assert.Equal([(null, 0L), (null, 0L), (null, 0L), ("e", 0L)], layout.Rows.Skip(2).Select(r => (r.After, r.AfterDistance)));
        Assert.Equal("6..11", layout.Total.Text());
    }

    [Fact]
    public void ARowOfVaryingSizeMovesTheRowsAfterIt()
    {
        var project = Project("struct: S\nfields:\n  - {name: a, type: varint32}\n  - {name: b, type: u8}\n  - {name: c, type: u8}\n");
        var layout = LayoutOf(project, "S");
        Assert.Equal(0L, layout.Rows[0].Offset);
        Assert.Equal([("a", 0L), ("a", 1L)], layout.Rows.Skip(1).Select(r => (r.After!, r.AfterDistance)));
        Assert.Equal("3..7", layout.Total.Text());
    }

    [Fact]
    public void VirtualFieldsAreNotOnTheWire()
    {
        var project = Project("struct: S\nfields:\n  - {name: a, type: u8}\n  - {name: v, type: u32, computed: \"a * 2\", virtual: true}\n  - {name: c, type: u8}\n");
        var layout = LayoutOf(project, "S");
        Assert.Equal(RowKind.Virtual, layout.Rows[1].Kind);
        Assert.True(layout.Rows[1].Virtual);
        Assert.Null(layout.Rows[1].Offset);
        Assert.Equal(SizeRange.Zero, layout.Rows[1].Size);
        Assert.Equal(1L, layout.Rows[2].Offset);
        Assert.Equal(SizeRange.Exact(2), layout.Total);
    }

    [Fact]
    public void AlignWithAnExactStartHasAnExactSize()
    {
        var project = Project("struct: S\nfields:\n  - {name: a, type: u8}\n  - {name: b, type: u32}\n  - {name: pad, type: {align: 8}}\n  - {name: c, type: u8}\n  - {name: end, type: {align: 4}}\n");
        var layout = LayoutOf(project, "S");
        Assert.Equal(["1", "4", "3", "1", "3"], layout.Rows.Select(r => r.Size.Text()));
        Assert.Equal(RowKind.Align, layout.Rows[2].Kind);
        Assert.Equal([0L, 1L, 5L, 8L, 9L], layout.Rows.Select(r => r.Offset!.Value));
        Assert.Equal(SizeRange.Exact(12), layout.Total);
    }

    [Fact]
    public void AlignAtTheStartOfAStructTakesNothing()
    {
        var project = Project("struct: S\nfields:\n  - {name: pad, type: {align: 8}}\n  - {name: a, type: u8}\n");
        Assert.Equal("0", LayoutOf(project, "S").Rows[0].Size.Text());
    }

    [Fact]
    public void AlignWithAnUnknownStartHasAnInterval()
    {
        var project = Project("struct: S\nfields:\n  - {name: a, type: varint32}\n  - {name: pad, type: {align: 512, max: 512}}\n  - {name: b, type: u8}\n");
        var layout = LayoutOf(project, "S");
        Assert.Equal("0..511", layout.Rows[1].Size.Text());
        // Whatever the length of a, the padding ends at 512.
        Assert.Equal(512L, layout.Rows[2].Offset);
        Assert.Equal("513", layout.Total.Text());
    }

    [Fact]
    public void AlignCountsFromTheFieldItNames()
    {
        var project = Project(
            "struct: S\nfields:\n  - {name: a, type: u8}\n  - {name: b, type: u8}\n  - {name: pad, type: {align: 4, from: b}}\n  - {name: c, type: u8}\n" +
            "  - {name: pad2, type: {align: 4}}\n");
        var layout = LayoutOf(project, "S");
        // From b (offset 1) the content is 1 byte, so 3 bytes of padding follow; pad2 counts from the start: 6 -> 2 bytes.
        Assert.Equal(["1", "1", "3", "1", "2"], layout.Rows.Select(r => r.Size.Text()));
        Assert.Equal([0L, 1L, 2L, 5L, 6L], layout.Rows.Select(r => r.Offset!.Value));
    }

    [Fact]
    public void AlignFromAFieldWithAnUnknownStartHasAnInterval()
    {
        var project = Project("struct: S\nfields:\n  - {name: a, type: varint32}\n  - {name: b, type: u8}\n  - {name: pad, type: {align: 4, from: b}}\n");
        Assert.Equal("0..3", LayoutOf(project, "S").Rows[2].Size.Text());
    }

    [Fact]
    public void ASectionHeaderIsExactlyOneBlock()
    {
        var project = Project(
            "struct: Header\nfields:\n  - {name: magic, type: i32}\n  - {name: version, type: i32}\n  - {name: reserved, type: \"bytes[12]\"}\n" +
            "  - {name: a, type: Id}\n  - {name: padding, type: {align: 512, max: 512, check: ignore}}\n", Id);
        var layout = LayoutOf(project, "Header");
        Assert.Equal(["4", "4", "12", "5", "487"], layout.Rows.Select(r => r.Size.Text()));
        Assert.Equal(SizeRange.Exact(512), layout.Total);
    }

    [Fact]
    public void SizedRegionsWithAFixedLengthAreExact()
    {
        var project = Project("struct: S\nfields:\n  - {name: a, type: u8}\n  - {name: r, type: {sized: Pair, length: 16, fill: zero}}\n  - {name: b, type: u8}\n", Pair);
        var layout = LayoutOf(project, "S");
        Assert.Equal([0L, 1L, 17L], layout.Rows.Select(r => r.Offset!.Value));
        Assert.Equal(SizeRange.Exact(18), layout.Total);
    }

    [Fact]
    public void NestedStructsContributeTheirTotals()
    {
        var project = Project(
            "struct: Outer\nfields:\n  - {name: head, type: u8}\n  - {name: inner, type: Inner}\n  - {name: tail, type: u8}\n",
            "struct: Inner\nfields:\n  - {name: a, type: u16}\n  - {name: b, type: varint32}\n");
        var layout = LayoutOf(project, "Outer");
        Assert.Equal("3..7", layout.Rows[1].Size.Text());
        Assert.Null(layout.Rows[2].Offset);
        Assert.Equal("5..9", layout.Total.Text());
        Assert.Same(project.Find("Inner"), layout.Rows[1].Link);
    }

    [Fact]
    public void ParametersMakeSizesSymbolic()
    {
        var project = Project(
            "struct: P\nparams: {n: u8}\nfields:\n  - {name: a, type: u8}\n  - {name: data, type: \"u16[n]\"}\n  - {name: b, type: {bits: {uint: n}}}\n");
        var layout = LayoutOf(project, "P");
        Assert.Equal("n * 2", layout.Rows[1].Size.Text());
        Assert.Equal("1+", layout.Total.Text());
    }

    [Fact]
    public void ATypeThatContainsItselfHasNoUpperBound()
    {
        var project = Project("struct: A\nfields:\n  - {name: b, type: \"B?\"}\n", "struct: B\nfields:\n  - {name: a, type: \"A?\"}\n  - {name: c, type: u8}\n");
        var a = LayoutOf(project, "A");
        var b = LayoutOf(project, "B");
        Assert.Null(a.Total.Max);
        Assert.Null(b.Total.Max);
        Assert.Equal(1, a.Total.Min);
        Assert.Equal(2, b.Total.Min);
    }

    [Fact]
    public void AnAliasCycleDoesNotHang()
    {
        var project = Project("alias: A\ntype: \"B[]\"\n", "alias: B\ntype: \"A[]\"\n");
        var layout = new LayoutAnalyzer(project).Of((AliasDef)project.Find("A")!);
        Assert.Null(layout.Size.Max);
    }

    private const string StructA = "struct: A\nfields:\n  - {name: x, type: u8}\n  - {name: b, type: B}\n";
    private const string StructB = "struct: B\nfields:\n  - {name: y, type: u8}\n  - {name: a, type: \"A?\"}\n";

    [Fact]
    public void TheSizeOfAnEnclosingTypeDoesNotDependOnWhichOfTwoTypesIsAskedFirst()
    {
        // A contains B contains A. The inner one is cut to 0+ where it comes round again: the result for each type is the
        // one computed from that type alone, wherever it was asked for.
        foreach (var order in new[] { new[] { "A", "B" }, ["B", "A"], ["A", "B", "A", "B"], ["B", "A", "B"] })
        {
            var project = Project(StructA, StructB);
            var analyzer = new LayoutAnalyzer(project);
            foreach (var name in order) analyzer.Of((StructDef)project.Find(name)!);
            Assert.Equal("3+", analyzer.Of((StructDef)project.Find("A")!).Total.Text());
            Assert.Equal("2+", analyzer.Of((StructDef)project.Find("B")!).Total.Text());
        }
    }

    [Fact]
    public void ARecursiveVariantHasItsTrueMinimumInEveryOrder()
    {
        // The leaf takes 2 bytes with the tag, and a node holds two trees of at least that: the rounds over the group find 2 and 4.
        // Whichever of the two is asked first makes no difference.
        string[] definitions =
        [
            "variant: Tree\ntag: u8\ncases:\n  - {name: leaf, tag: 0, type: u8}\n  - {name: node, tag: 1, type: Node}\n",
            "struct: Node\nfields:\n  - {name: l, type: Tree}\n  - {name: r, type: Tree}\n",
        ];
        foreach (var order in new[] { new[] { "Tree", "Node" }, ["Node", "Tree"] })
        {
            var project = Project(definitions);
            var analyzer = new LayoutAnalyzer(project);
            foreach (var name in order) _ = analyzer.SizeOf(project.Find(name)!);
            Assert.Equal("2+", analyzer.SizeOf(project.Find("Tree")!).Text());
            Assert.Equal("4+", analyzer.SizeOf(project.Find("Node")!).Text());
        }
    }

    [Fact]
    public void ALargerCycleGivesTheSameSizesInEveryOrder()
    {
        string[] definitions = Enumerable.Range(0, 6).Select(i =>
            $"struct: C{i}\nfields:\n  - {{name: v, type: u8}}\n  - {{name: next, type: \"C{(i + 1) % 6}?\"}}\n  - {{name: other, type: \"C{(i + 3) % 6}?\"}}\n").ToArray();
        string[] Sizes(IEnumerable<int> order)
        {
            var project = Project(definitions);
            var analyzer = new LayoutAnalyzer(project);
            foreach (var i in order) _ = analyzer.SizeOf(project.Find($"C{i}")!);
            return Enumerable.Range(0, 6).Select(i => analyzer.SizeOf(project.Find($"C{i}")!).Text()).ToArray();
        }

        var expected = Sizes([0, 1, 2, 3, 4, 5]);
        Assert.All(expected, size => Assert.EndsWith("+", size));
        Assert.Equal(expected, Sizes([5, 4, 3, 2, 1, 0]));
        Assert.Equal(expected, Sizes([3, 0, 5, 1, 4, 2]));
        Assert.Equal(expected, Sizes([2, 2, 4]));
    }

    private static string[] ChainSizes(int length, IEnumerable<int> order)
    {
        var definitions = Enumerable.Range(0, length).Select(i => i == length - 1
            ? $"struct: N{i}\nfields:\n  - {{name: v, type: u8}}\n"
            : $"struct: N{i}\nfields:\n  - {{name: v, type: u8}}\n  - {{name: next, type: N{i + 1}}}\n").ToArray();
        var project = Project(definitions);
        var analyzer = new LayoutAnalyzer(project);
        foreach (var i in order) _ = analyzer.SizeOf(project.Find($"N{i}")!);
        return Enumerable.Range(0, length).Select(i => analyzer.SizeOf(project.Find($"N{i}")!).Text()).ToArray();
    }

    [Fact]
    public void DeeplyNestedStructsAreMeasured()
    {
        var sizes = ChainSizes(100, Enumerable.Range(0, 100));
        Assert.Equal("100", sizes[0]);
        Assert.Equal("1", sizes[99]);
        Assert.Equal("51", sizes[49]);
    }

    [Fact]
    public void AVeryLongChainOfStructsIsMeasuredInAnyOrderWithoutDeepRecursion()
    {
        var forward = ChainSizes(5000, Enumerable.Range(0, 5000));
        Assert.Equal("1", forward[4999]);
        Assert.Equal("5000", forward[0]);
        Assert.Equal("2501", forward[2499]);
        Assert.Equal(forward, ChainSizes(5000, Enumerable.Range(0, 5000).Reverse()));
        Assert.Equal(forward, ChainSizes(5000, [3000, 0, 4999, 100, 20, 4000]));
    }

    [Theory]
    [InlineData("{align: 0}", "0")]
    [InlineData("{align: -4}", "0")]
    [InlineData("{bits: {bitvar: 0}}", "0+")]
    [InlineData("{bits: {bitvar: -2}}", "0+")]
    [InlineData("{bits: {bitvar: 3, max: 0}}", "1")]
    [InlineData("{bits: {bitvar: 3, max: -5}}", "1")]
    [InlineData("{bits: {uint: -3}}", "0")]
    public void InvalidDefinitionsGiveSizesWithoutFailing(string type, string expected) => Assert.Equal(expected, SizeOfField(type));

    [Fact]
    public void BitVariableSizesNeverHaveAMinimumAboveTheMaximum()
    {
        var project = Project("struct: S\nfields:\n  - {name: v, type: {bitvar: 3, max: 0}}\n  - {name: w, type: {bitvar: -2}}\n");
        var layout = LayoutOf(project, "S");
        Assert.Equal("4", layout.Rows[0].Size.Text());
        Assert.Equal("0+", layout.Rows[1].Size.Text());
        Assert.Equal(SizeRange.AtLeast(4), layout.Total);
        Assert.All(layout.Rows, row => Assert.True(row.Size.Max is not { } max || max >= row.Size.Min));
    }

    [Fact]
    public void ASizeThatOverflowsIsSaturatedNotWrapped()
    {
        var project = Project("struct: S\nfields:\n  - {name: v, type: \"u8[2000000000][2000000000][2000000000]\"}\n  - {name: w, type: u8}\n");
        var layout = LayoutOf(project, "S");
        Assert.True(layout.Rows[0].Size.IsSaturated);
        Assert.Equal("huge", layout.Rows[0].Size.PlainText());
        Assert.True(layout.Total.IsSaturated);
        Assert.Null(layout.Total.Max);
    }

    [Fact]
    public void ASaturatedSumDoesNotGetAnUpperBoundThatIsTheLargestNumber()
    {
        var huge = new SizeRange(long.MaxValue - 1, long.MaxValue - 1);
        Assert.Null(huge.Plus(SizeRange.Exact(5)).Max);
        Assert.Equal(SizeRange.Between(8, 8), SizeRange.Between(3, 3).Plus(SizeRange.Exact(5)));
    }

    [Fact]
    public void ASizedStringOrBytesInsideAFixedRegionCannotBeLongerThanTheRegion()
    {
        var project = Project("alias: Region\ntype: {sized: \"bytes[u8]\", length: 8, fill: zero}\n", "alias: Wide\ntype: {sized: {string: utf8, length: varint32}, length: 130, fill: zero}\n");
        var analyzer = new LayoutAnalyzer(project);
        var region = analyzer.Of((AliasDef)project.Find("Region")!);
        Assert.Equal(["1", "0..7", "0..7"], region.Rows.Select(r => r.Size.Text()));
        var wide = analyzer.Of((AliasDef)project.Find("Wide")!);
        Assert.Equal(["1..2", "0..129"], wide.Rows.Take(2).Select(r => r.Size.Text()));
    }

    [Fact]
    public void BitfieldRowsGoFromTheMostSignificantBitDownAndFillTheGaps()
    {
        var project = Project("bitfield: B\ntype: u16\nfields: [{a: 3}, {b: 5}]\n", "bitfield: L\ntype: u8\nlsbFirst: true\nfields: [{a: 3}, {b: 2}]\n");
        var analyzer = new LayoutAnalyzer(project);
        var big = analyzer.Of((BitfieldDef)project.Find("B")!);
        Assert.Equal(["a:15..13", "b:12..8", "(unused):7..0"], big.Rows.Select(r => $"{r.Name}:{r.High}..{r.Low}"));
        Assert.Equal(SizeRange.Exact(2), big.Size);
        var little = analyzer.Of((BitfieldDef)project.Find("L")!);
        Assert.Equal(["(unused):7..5", "b:4..3", "a:2..0"], little.Rows.Select(r => $"{r.Name}:{r.High}..{r.Low}"));
        Assert.Equal(8, little.BaseBits);
    }

    [Fact]
    public void ABitfieldWithAGapInTheMiddleOfNothingHasNoGaps()
    {
        var project = Project("bitfield: B\ntype: u8\nfields: [{a: 4}, {b: 4}]\n");
        Assert.DoesNotContain(new LayoutAnalyzer(project).Of((BitfieldDef)project.Find("B")!).Rows, r => r.Member == null);
    }

    [Fact]
    public void EnumsAreAsBigAsTheirWireType()
    {
        var project = Project(DefaultEnum, Mode);
        var analyzer = new LayoutAnalyzer(project);
        Assert.Equal("1..5", analyzer.Of((EnumDef)project.Find("Wide")!).Size.Text());
        Assert.Equal("1", analyzer.Of((EnumDef)project.Find("Mode")!).Size.Text());
    }

    [Fact]
    public void AliasesAreAsBigAsTheirTarget()
    {
        var project = Project(Id, "alias: Table\ntype: \"Id[10]\"\n");
        var analyzer = new LayoutAnalyzer(project);
        Assert.Equal("5", analyzer.Of((AliasDef)project.Find("Id")!).Size.Text());
        Assert.Equal("50", analyzer.Of((AliasDef)project.Find("Table")!).Size.Text());
        Assert.Empty(analyzer.Of((AliasDef)project.Find("Id")!).Rows);
    }

    [Fact]
    public void AFixedStringAliasFallsApartIntoLengthCharactersAndFill()
    {
        var project = Project("alias: Fixed7\ntype: {sized: {string: ascii, length: u8, max: 7}, length: 8, fill: zero, check: ignore}\n");
        var layout = new LayoutAnalyzer(project).Of((AliasDef)project.Find("Fixed7")!);
        Assert.Equal("8", layout.Size.Text());
        Assert.Equal(["(length)", "(characters)", "(fill)"], layout.Rows.Select(r => r.Name));
        Assert.Equal(["1", "0..7", "0..7"], layout.Rows.Select(r => r.Size.Text()));
        Assert.Equal([0L, 1L], layout.Rows.Take(2).Select(r => r.Offset!.Value));
        Assert.Null(layout.Rows[2].Offset);
        Assert.Equal("(characters)", layout.Rows[2].After);
        Assert.Equal([SyntheticRole.Length, SyntheticRole.Characters, SyntheticRole.Fill], layout.Rows.Select(r => r.Role));
        Assert.All(layout.Rows, row => Assert.Equal(RowKind.Synthetic, row.Kind));
    }

    [Fact]
    public void APrefixedStringAndBytesFallApart()
    {
        var project = Project("alias: Text\ntype: {string: utf8, length: varint32, max: 10}\n", "alias: Blob\ntype: \"bytes[u16]\"\n", "alias: Plain\ntype: u8\n");
        var analyzer = new LayoutAnalyzer(project);
        var text = analyzer.Of((AliasDef)project.Find("Text")!);
        Assert.Equal(["(length)", "(characters)"], text.Rows.Select(r => r.Name));
        Assert.Equal(["1", "0..30"], text.Rows.Select(r => r.Size.Text()));
        var blob = analyzer.Of((AliasDef)project.Find("Blob")!);
        Assert.Equal(["(length)", "(content)"], blob.Rows.Select(r => r.Name));
        Assert.Equal(["2", "0+"], blob.Rows.Select(r => r.Size.Text()));
        Assert.Empty(analyzer.Of((AliasDef)project.Find("Plain")!).Rows);
    }

    [Theory]
    [InlineData("{string: ascii, length: varuint32}", "1..5")]
    [InlineData("{string: ascii, length: varint32}", "1..5")]
    [InlineData("{string: ascii, length: zigzag32}", "1..5")]
    [InlineData("{string: ascii, length: varuint64}", "1..10")]
    [InlineData("{string: ascii, length: varint64}", "1..10")]
    [InlineData("{string: ascii, length: zigzag64}", "1..10")]
    [InlineData("\"bytes[varint64]\"", "1..10")]
    public void TheLengthOfAnAliasIsAsLongAsTheBiggestVarintOfItsPrefix(string type, string expected)
    {
        var project = Project($"alias: A\ntype: {type}\n");
        Assert.Equal(expected, new LayoutAnalyzer(project).Of((AliasDef)project.Find("A")!).Rows[0].Size.Text());
    }

    [Theory]
    [InlineData("{string: ascii, length: zigzag32, max: 63}", "1", "0..63")]
    [InlineData("{string: ascii, length: zigzag32, max: 64}", "1..2", "0..64")]
    [InlineData("{string: ascii, length: varint64, max: 128}", "1..2", "0..128")]
    [InlineData("{string: mutf8, length: u8, max: 100}", "1", "0..255")]
    [InlineData("{string: ascii, length: i8, max: 200}", "1", "0..127")]
    public void TheLengthRowOfAnAliasFitsTheLargestStringTheMaxAllows(string type, string length, string characters)
    {
        var project = Project($"alias: A\ntype: {type}\n");
        var rows = new LayoutAnalyzer(project).Of((AliasDef)project.Find("A")!).Rows;
        Assert.Equal([length, characters], rows.Select(r => r.Size.Text()));
    }

    [Fact]
    public void ConstantsAndSymbolicSizesAreFormatted()
    {
        Assert.Equal("4", SizeRange.Exact(4).Text());
        Assert.Equal("1..5", SizeRange.Between(1, 5).Text());
        Assert.Equal("8+", SizeRange.AtLeast(8).Text());
        Assert.Equal("0x1f", LayoutNumbers.Format(31, NumberBase.Hex));
        Assert.Equal("-0x10", LayoutNumbers.Format(-16, NumberBase.Hex));
        Assert.Equal("0x1..0x5", SizeRange.Between(1, 5).Text(NumberBase.Hex));
        Assert.Equal("count", SizeRange.Symbolic("count").Text());
        Assert.Equal(SizeRange.Between(3, 7), SizeRange.Between(1, 2).Plus(SizeRange.Between(2, 5)));
        Assert.Equal(SizeRange.AtLeast(3), SizeRange.Between(1, 2).Plus(SizeRange.AtLeast(2)));
        Assert.Equal(SizeRange.Between(0, 2), SizeRange.Exact(2).OrAbsent());
        Assert.Equal(SizeRange.Between(1, 9), SizeRange.Exact(1).Hull(SizeRange.Between(4, 9)));
        Assert.Equal(SizeRange.AtLeast(1), SizeRange.Exact(1).Hull(SizeRange.AtLeast(4)));
        Assert.Equal(SizeRange.Between(4, 8), SizeRange.Between(1, 2).Times(4));
        Assert.True(SizeRange.Exact(0).IsExact);
        Assert.False(SizeRange.Symbolic("n", 1, 1).IsExact);
    }

    [Fact]
    public void NumbersDoNotDependOnTheCulture()
    {
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            Assert.Equal("1234567", SizeRange.Exact(1234567).Text());
            Assert.Equal("0.25", LayoutNumbers.Format(0.25m, NumberBase.Decimal));
            Assert.Equal("-1.5", LayoutNumbers.Format(-1.5m, NumberBase.Decimal));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void AMemoizedLayoutIsTheSameObject()
    {
        var project = Project(Pair);
        var analyzer = new LayoutAnalyzer(project);
        Assert.Same(analyzer.Of((StructDef)project.Find("Pair")!), analyzer.Of((StructDef)project.Find("Pair")!));
    }

    // ------------------------------------------------------------------ lists that end by a condition

    [Fact]
    public void AListThatEndsByAConditionTakesAtLeastOneElement()
    {
        Assert.Equal("6+", SizeOfField("{array: Pair, until: \"x == 0\"}", Pair));
        Assert.Equal("1+", SizeOfField("{array: u8, until: \"false\"}"));
    }

    [Fact]
    public void AListThatEndsWhenItsWeightsAddUpHasNoMinimum() => Assert.Equal("0+", SizeOfField("{array: bit, total: 8}"));

    [Fact]
    public void ATotalIsTheSumOfTheRowsAndNotJustTheLastOne()
    {
        var project = Project("struct: S\nfields:\n  - {name: a, type: u16}\n  - {name: b, type: varint32}\n  - {name: c, type: \"u8?\"}\n");
        Assert.Equal("4..9", LayoutOf(project, "S").Total.Text());
    }

    // ------------------------------------------------------------------ variants with a tag at the use site

    [Fact]
    public void AVariantWithATagOfItsOwnIsAsBigAsItsCasesWhereTheFieldGivesTheTag()
    {
        var project = Project(
            "variant: StrTag\ntag: {string: ascii, length: u8, max: 8}\ncases:\n  - {name: a, type: u8, tag: a}\n  - {name: b, type: u16, tag: b}\n  - {name: c, tag: c}\n",
            "struct: UseStr\nfields:\n  - {name: k, type: string}\n  - {name: body, type: {type: StrTag, tag: k}}\n  - {name: own, type: StrTag}\n");
        var layout = LayoutOf(project, "UseStr");
        // With the tag of the field: only the cases. Without: the tag (1 to 9 bytes) and a case.
        Assert.Equal("0..2", layout.Rows[1].Size.Text());
        Assert.Equal("1..11", layout.Rows[2].Size.Text());
        var variant = new LayoutAnalyzer(project).Of((VariantDef)project.Find("StrTag")!);
        Assert.Equal("0..2", variant.Payload.Text());
        Assert.Equal("1..11", variant.Total.Text());
        Assert.Equal(["UseStr.body=k"], variant.UsedBy.Select(u => $"{u.Owner.Name}.{u.Field.Name}={u.Tag}"));
    }

    [Fact]
    public void TheUsersOfAVariantAreInTheOrderOfTheirNamesNotOfTheCulture()
    {
        // Ordinal: the capital letters come before the small ones, in every culture.
        var project = Project(
            "variant: Body\ncases:\n  - {name: a, tag: 0, type: u8}\n",
            "struct: alpha\nfields:\n  - {name: k, type: u8}\n  - {name: body, type: Body, tag: k}\n",
            "struct: Beta\nfields:\n  - {name: k, type: u8}\n  - {name: body, type: Body, tag: k}\n");
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            var users = new LayoutAnalyzer(project).Of((VariantDef)project.Find("Body")!).UsedBy;
            Assert.Equal(["Beta", "alpha"], users.Select(u => u.Owner.Name));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previous;
        }
    }

    // ------------------------------------------------------------------ rows that follow a row

    [Fact]
    public void ARowFollowsOnlyRowsThatAreAlwaysThere()
    {
        // ChunkBlob-like: the lengths exist only with a compression, the data only without one.
        var project = Project(
            "struct: Blob\nfields:\n  - {name: version, type: varint32}\n  - {name: compression, type: u8}\n  - {name: compressedLength, type: i32, if: \"compression != 0\"}\n" +
            "  - {name: uncompressedLength, type: i32, if: \"compression != 0\"}\n  - {name: data, type: \"u8[4]\", if: \"compression == 0\"}\n  - {name: tail, type: u8}\n  - {name: end, type: varint32}\n  - {name: last, type: u8}\n");
        var layout = LayoutOf(project, "Blob");
        Assert.Equal([null, "version", "version", null, null, null, null, "end"], layout.Rows.Select(r => r.After));
        // compression follows version at once; compressedLength follows it by the byte of compression. What comes after a row that may be
        // missing has nothing to follow, until a row that is always there but of varying size.
        Assert.Equal([0L, 0L, 1L], layout.Rows.Take(3).Select(r => r.AfterDistance));
        Assert.All(layout.Rows.Where(r => r.After != null), row => Assert.False(layout.Rows.Single(other => other.Name == row.After).Conditional));
    }

    [Fact]
    public void AnOffsetThatDoesNotFitInANumberIsNotWrappedAround()
    {
        var huge = "\"u8[2000000000][2000000000]\"";
        var project = Project($"struct: S\nfields:\n  - {{name: a, type: {huge}}}\n  - {{name: b, type: {huge}}}\n  - {{name: c, type: {huge}}}\n  - {{name: d, type: {huge}}}\n  - {{name: e, type: u8}}\n  - {{name: f, type: u8}}\n");
        var layout = LayoutOf(project, "S");
        // Two of them still fit (8 * 10^18), the third ends at 1.2 * 10^19, which is more than a long can say: from there on the rows follow a row.
        Assert.Equal([0L, 4_000_000_000_000_000_000L, 8_000_000_000_000_000_000L], layout.Rows.Take(3).Select(r => r.Offset!.Value));
        Assert.All(layout.Rows, row => Assert.True(row.Offset is null or >= 0, $"{row.Name}: {row.Offset}"));
        Assert.Equal([null, null, null, "c", "c", "c"], layout.Rows.Select(r => r.After));
        Assert.Equal([0L, 0L, 0L, 0L, 4_000_000_000_000_000_000L, 4_000_000_000_000_000_001L], layout.Rows.Select(r => r.AfterDistance));
        Assert.True(layout.Total.IsSaturated);
    }

    // ------------------------------------------------------------------ padding at the end

    [Theory]
    [InlineData("varint32", "{align: 512, max: 512}", "512")]
    [InlineData("varint32", "{align: 512}", "512")]
    [InlineData("varint32", "{align: 4}", "4..8")]
    [InlineData("u32", "{align: 4}", "4")]
    [InlineData("u32", "{align: 4, max: 4}", "4")]
    [InlineData("\"u8[]\"", "{align: 512}", "512+")]
    [InlineData("\"u8[]\"", "{align: 512, max: 1000}", "512..1024")]
    public void AStructThatEndsInPaddingIsAWholeNumberOfSteps(string first, string align, string expected)
    {
        var project = Project($"struct: S\nfields:\n  - {{name: a, type: {first}}}\n  - {{name: pad, type: {align}}}\n");
        Assert.Equal(expected, LayoutOf(project, "S").Total.Text());
    }

    [Fact]
    public void PaddingFromAFieldIsNotAWholeNumberOfStepsFromTheStart()
    {
        var project = Project("struct: S\nfields:\n  - {name: a, type: u8}\n  - {name: b, type: varint32}\n  - {name: pad, type: {align: 4, from: b}}\n");
        // Counted from b: b takes 1 to 5 bytes, which is up to 4 with the padding, so 5 to 9 bytes in all.
        Assert.Equal("2..9", LayoutOf(project, "S").Total.Text());
    }

    [Fact]
    public void ARowAfterPaddingWithOnlyOnePossibleLengthHasAnExactOffset()
    {
        var project = Project("struct: S\nfields:\n  - {name: a, type: varint32}\n  - {name: pad, type: {align: 8, max: 8}}\n  - {name: b, type: u8}\n  - {name: c, type: u8}\n");
        var layout = LayoutOf(project, "S");
        Assert.Equal([0L, 8L, 9L], new[] { layout.Rows[0].Offset!.Value, layout.Rows[2].Offset!.Value, layout.Rows[3].Offset!.Value });
        Assert.Equal(SizeRange.Exact(10), layout.Total);
    }

    [Fact]
    public void ATotalAfterPaddingAgreesWithTheSimulator()
    {
        var project = Project(
            "struct: Journal\nfields:\n  - {name: a, type: u32}\n  - {name: b, type: varint32}\n  - {name: pad, type: {align: 4096, max: 4096}}\n",
            "struct: Blob\nfields:\n  - {name: v, type: varint32}\n  - {name: data, type: \"u8[]\"}\n  - {name: pad, type: {align: 512}}\n");
        var result = FormatStudio.Testing.LayoutVerifier.Check(project, iterations: 60);
        Assert.True(result.Ok, string.Join("\n", result.Failures));
        Assert.Equal(2, result.Checked);
        Assert.Equal(SizeRange.Exact(4096), LayoutOf(project, "Journal").Total);
        Assert.Equal(SizeRange.AtLeast(512), LayoutOf(project, "Blob").Total);
    }
}
