using System.Text.Json;
using System.Text.Json.Nodes;
using FormatStudio.Layout;
using FormatStudio.Model;
using FormatStudio.Simulation;
using static FormatStudio.Tests.Layout.LayoutKit;

namespace FormatStudio.Tests.Layout;

/// <summary>
/// The upper bounds of the layout analyzer against the simulator, construct by construct. Random values (see
/// <c>LayoutSimulatorAgreementTests</c>) are small, so they show a wrong lower bound or offset but hardly ever a wrong upper
/// bound: here the biggest value of each construct is written and must take exactly the most the analyzer says.
/// </summary>
public class LayoutBoundsTests
{
    private static (SizeRange Total, int Length) Measure(string type, string json, params string[] others)
    {
        var project = WithField(type, others);
        var total = new LayoutAnalyzer(project).Of((StructDef)project.Find("T")!).Total;
        var encoded = new Codec(project).Encode(new NamedRef("T"), JsonNode.Parse($"{{\"f\": {json}}}"));
        Assert.True(encoded.Success, string.Join("\n", encoded.Diagnostics));
        return (total, encoded.Bytes.Length);
    }

    [Theory]
    [InlineData("varint32", "-1", 5)]
    [InlineData("varuint32", "4294967295", 5)]
    [InlineData("zigzag32", "-2147483648", 5)]
    [InlineData("varint64", "-1", 10)]
    [InlineData("zigzag64", "-9223372036854775808", 10)]
    [InlineData("{string: ascii, length: u8, max: 5}", "\"abcde\"", 6)]
    [InlineData("{string: utf8, length: u8, max: 4}", "\"€€€€\"", 13)]
    [InlineData("{string: mutf8, length: u16, max: 2}", "\"€€\"", 8)]
    [InlineData("{string: utf16le, length: u8, max: 3}", "\"abc\"", 7)]
    [InlineData("{string: ascii, length: varint32, max: 200}", "\"{200}\"", 202)]
    // The zigzag prefix of 100 is 200, which needs two bytes; a plain varint64 of 100 needs one.
    [InlineData("{string: ascii, length: zigzag32, max: 100}", "\"{100}\"", 102)]
    [InlineData("{string: ascii, length: zigzag64, max: 100}", "\"{100}\"", 102)]
    [InlineData("{string: ascii, length: varint64, max: 100}", "\"{100}\"", 101)]
    [InlineData("{string: ascii, length: varint32, max: 127}", "\"{127}\"", 128)]
    [InlineData("{string: ascii, length: varint32, max: 128}", "\"{128}\"", 130)]
    [InlineData("{string: ascii, length: zigzag32, max: 63}", "\"{63}\"", 64)]
    [InlineData("{string: ascii, length: zigzag32, max: 64}", "\"{64}\"", 66)]
    [InlineData("{string: ascii, length: zero, max: 3}", "\"abc\"", 4)]
    [InlineData("\"u8?\"", "5", 2)]
    [InlineData("{bits: {uint: 12}}", "4095", 2)]
    [InlineData("{bits: {bitvar: 3}}", "4294967295", 6)]
    [InlineData("{bits: {array: bit, length: 8}, always: true}", "[1, 1, 1, 1, 1, 1, 1, 1]", 2)]
    public void TheBiggestValueTakesExactlyTheUpperBound(string type, string json, int expectedMaximum)
    {
        // "{200}" stands for a string of 200 letters.
        foreach (var count in new[] { 63, 64, 100, 127, 128, 200 }) json = json.Replace($"{{{count}}}", new string('a', count));
        var (total, length) = Measure(type, json);
        Assert.Equal(expectedMaximum, total.Max);
        Assert.Equal(expectedMaximum, length);
    }

    [Theory]
    [InlineData("{string: mutf8, length: u8, max: 100}", 85, "€", 255, 256)]
    [InlineData("{string: ascii, length: i8, max: 200}", 127, "a", 127, 128)]
    [InlineData("{string: ascii, length: u8, max: 255}", 255, "a", 255, 256)]
    [InlineData("{string: utf16le, length: u16, max: 30000}", 30000, "a", 60000, 60002)]
    public void AFixedWidthLengthPrefixCannotCountMoreThanItsTypeHolds(string type, int characters, string letter, int contentBytes, int expectedMaximum)
    {
        // 100 characters of up to three bytes are 300 bytes, but a u8 prefix says at most 255: the writer could not write more.
        var (total, length) = Measure(type, JsonSerializer.Serialize(string.Concat(Enumerable.Repeat(letter, characters))));
        Assert.Equal(expectedMaximum, total.Max);
        Assert.Equal(expectedMaximum, length);
        Assert.Equal(contentBytes, length - (type.Contains("u16") ? 2 : 1));
    }

    [Fact]
    public void ThePrefixCapacityOnlyLimitsWhatItCanReallyHold()
    {
        // A u16 holds 65535 bytes: the 300 bytes of 100 characters fit, so nothing is cut.
        Assert.Equal("302", SizeOfField("{string: mutf8, length: u16, max: 100}").Split("..")[^1]);
        Assert.Equal("1..256", SizeOfField("{string: mutf8, length: u8, max: 100}"));
        Assert.Equal("1..128", SizeOfField("{string: ascii, length: i8, max: 200}"));
        Assert.Equal("1..302", SizeOfField("{string: mutf8, length: varint32, max: 100}"));
    }

    [Fact]
    public void ThePresenceByteComesBeforeTheBiggestValueOfAnOptional()
    {
        var (total, length) = Measure("\"Pair?\"", "{\"x\": 1, \"y\": 2}", "struct: Pair\nfields:\n  - {name: x, type: i32}\n  - {name: y, type: i16}\n");
        Assert.Equal(7, total.Max);
        Assert.Equal(7, length);
        Assert.Equal(1, total.Min);
    }

    [Fact]
    public void AVariantIsAsBigAsItsBiggestCaseAndTheTag()
    {
        const string variant = "variant: V\ntag: u8\ncases:\n  - {name: a, tag: 0, type: u8}\n  - {name: b, tag: 1, type: u32}\n  - {name: c, tag: 2}\n";
        var (total, length) = Measure("V", "{\"b\": 1}", variant);
        Assert.Equal((1, 5), (total.Min, total.Max));
        Assert.Equal(5, length);
        Assert.Equal(1, Measure("V", "\"c\"", variant).Length);
    }

    [Fact]
    public void AFieldWithATagOfItsOwnIsAsBigAsTheBiggestCaseWithoutTheTagOfTheVariant()
    {
        // The variant has a tag of its own, but the field gives the tag, so nothing of it is written.
        var project = Project(
            "variant: V\ntag: {string: ascii, length: u8, max: 8}\ncases:\n  - {name: a, type: u8, tag: a}\n  - {name: b, type: u16, tag: b}\n  - {name: c, tag: c}\n",
            "struct: T\nfields:\n  - {name: k, type: string}\n  - {name: body, type: {type: V, tag: k}}\n");
        var total = new LayoutAnalyzer(project).Of((StructDef)project.Find("T")!);
        Assert.Equal("0..2", total.Rows[1].Size.Text());
        var codec = new Codec(project);
        var encoded = codec.Encode(new NamedRef("T"), JsonNode.Parse("{\"k\": \"b\", \"body\": {\"b\": 7}}"));
        Assert.True(encoded.Success, string.Join("\n", encoded.Diagnostics));
        // The prefix and the letter of k, then the two bytes of b.
        Assert.Equal(4, encoded.Bytes.Length);
        Assert.True(LayoutVerifierAgrees(project));
    }

    private static bool LayoutVerifierAgrees(FormatStudio.Projects.FormatProject project)
    {
        var result = FormatStudio.Testing.LayoutVerifier.Check(project, iterations: 30);
        Assert.True(result.Ok, string.Join("\n", result.Failures));
        return true;
    }

    [Theory]
    [InlineData("{string: ascii, length: n, pad: zero, max: 4}", 10, "ab", 11)]
    [InlineData("{string: ascii, length: n, pad: terminated, max: 4}", 200, "ab", 201)]
    [InlineData("{string: ascii, length: n, pad: ' ', max: 4}", 9, "abcd", 10)]
    public void MaxLimitsTheCharactersButNotAPaddedFieldWhoseLengthIsAnExpression(string type, int n, string text, int expectedLength)
    {
        var project = Project($"struct: T\nfields:\n  - {{name: n, type: u8}}\n  - {{name: s, type: {type}}}\n");
        var layout = new LayoutAnalyzer(project).Of((StructDef)project.Find("T")!);
        Assert.Null(layout.Rows[1].Size.Max);
        Assert.Null(layout.Total.Max);
        var encoded = new Codec(project).Encode(new NamedRef("T"), JsonNode.Parse($"{{\"n\": {n}, \"s\": \"{text}\"}}"));
        Assert.True(encoded.Success, string.Join("\n", encoded.Diagnostics));
        Assert.Equal(expectedLength, encoded.Bytes.Length);
        Assert.True(encoded.Bytes.Length >= layout.Total.Min);
    }

    [Fact]
    public void WithoutPaddingMaxLimitsAnExpressionLengthString()
    {
        var project = Project("struct: T\nfields:\n  - {name: n, type: u8}\n  - {name: s, type: {string: ascii, length: n, max: 4}}\n");
        var layout = new LayoutAnalyzer(project).Of((StructDef)project.Find("T")!);
        Assert.Equal(4, layout.Rows[1].Size.Max);
        Assert.Equal(5, layout.Total.Max);
    }
}
