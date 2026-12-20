using System.Text.Json.Nodes;
using FormatStudio.Codegen;
using FormatStudio.Dsl;
using FormatStudio.Expressions;
using FormatStudio.Model;
using FormatStudio.Projects;
using FormatStudio.Simulation;
using FormatStudio.Testing;

namespace FormatStudio.Tests;

/// <summary>
/// <c>sizeof</c>, <c>crc32</c> and <c>verify</c>: the checksum itself, the simulator (sizes and checksums of fields, the field
/// that is being calculated, absent fields, verifying while decoding), the DSL, the validator and the generated code against the
/// simulator.
/// </summary>
public class SizeofCrcTests
{
    private static FormatProject Project(params string[] definitions)
    {
        var parsed = definitions.Select(yaml => DslReader.Read(yaml, "test.yaml", []) ?? throw new InvalidOperationException(yaml));
        var project = FormatProject.InMemory(parsed, new ProjectSettings { Defaults = { Endian = Endian.Little } });
        Validation.Validator.Validate(project);
        Assert.False(project.Diagnostics.HasErrors, string.Join("\n", project.Diagnostics));
        return project;
    }

    private static string Encode(FormatProject project, string type, string json)
    {
        var result = new Codec(project).Encode(type, JsonNode.Parse(json));
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        return Hex.Format(result.Bytes);
    }

    private static DecodeResult Decode(FormatProject project, string type, string hex) => new Codec(project).Decode(type, Hex.Parse(hex));

    private static JsonNode? DecodeValue(FormatProject project, string type, string hex)
    {
        var result = Decode(project, type, hex);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == Severity.Warning);
        Assert.Equal(Hex.Parse(hex).Length, result.Consumed);
        return result.Value;
    }

    private static string EncodeError(FormatProject project, string type, string json)
    {
        var result = new Codec(project).Encode(type, JsonNode.Parse(json));
        Assert.False(result.Success);
        return string.Join("\n", result.Diagnostics);
    }

    private static List<string> ValidationErrors(params string[] definitions)
    {
        var parsed = definitions.Select(yaml => DslReader.Read(yaml, "test.yaml", []) ?? throw new InvalidOperationException(yaml));
        var project = FormatProject.InMemory(parsed, new ProjectSettings { Defaults = { Endian = Endian.Little } });
        Validation.Validator.Validate(project);
        return project.Diagnostics.Where(d => d.Severity == Severity.Error).Select(d => d.Message).ToList();
    }

    // ------------------------------------------------------------------ the checksum

    [Fact]
    public void TheChecksumOfTheCheckStringIsTheKnownValue()
    {
        Assert.Equal(0xCBF43926u, Crc32.Compute("123456789"u8));
        Assert.Equal(0u, Crc32.Compute([]));
        Assert.Equal(0xE8B7BE43u, Crc32.Compute("a"u8));
        Assert.Equal(0x414FA339u, Crc32.Compute("The quick brown fox jumps over the lazy dog"u8));
    }

    [Fact]
    public void TheRuntimeAndTheSimulatorAgreeOnTheChecksum()
    {
        var random = new Random(3);
        for (var length = 0; length < 300; length += 7)
        {
            var data = new byte[length];
            random.NextBytes(data);
            Assert.Equal(Crc32.Compute(data), Runtime.FormatCrc32.Compute(data));
        }

        Assert.Equal(0xCBF43926u, Runtime.FormatCrc32.Compute("123456789"u8));
    }

    // ------------------------------------------------------------------ the simulator

    [Fact]
    public void TheChecksumIsOverTheEncodedBytesOfTheFields()
    {
        var project = Project("struct: T\nfields:\n  - {name: data, type: \"bytes[9]\"}\n  - {name: crc, type: u32, computed: \"crc32(data)\", verify: strict}\n");
        Assert.Equal("313233343536373839" + "26" + "39" + "f4" + "cb", Encode(project, "T", """{"data": "313233343536373839"}"""));
        var bigEndian = Project("struct: T\nfields:\n  - {name: data, type: \"bytes[9]\"}\n  - {name: crc, type: u32be, computed: \"crc32(data)\", verify: strict}\n");
        Assert.Equal("313233343536373839" + "cbf43926", Encode(bigEndian, "T", """{"data": "313233343536373839"}"""));
        Assert.Equal("""{"data":"313233343536373839","crc":3421780262}""", DecodeValue(project, "T", "313233343536373839" + "26" + "39" + "f4" + "cb")!.ToJsonString());
    }

    [Fact]
    public void ASizeIncludesTheFieldItIsCalculatedFor()
    {
        var project = Project("struct: T\nfields:\n  - {name: blocks, type: i32, computed: \"(sizeof(blocks, body) + 511) / 512\", verify: strict}\n  - {name: body, type: \"bytes[8]\"}\n");
        Assert.Equal("01000000" + "0102030405060708", Encode(project, "T", """{"body": "0102030405060708"}"""));
        DecodeValue(project, "T", "01000000" + "0102030405060708");
    }

    [Fact]
    public void ASizeIncludesAVariableFieldAndTheFixedSizeOfItself()
    {
        var project = Project("struct: T\nfields:\n  - {name: blocks, type: u16, computed: \"(sizeof(blocks, body) + 3) / 4\", verify: strict}\n  - {name: body, type: bytes}\n");
        // body takes 1 + n bytes (varuint32 prefix), blocks 2.
        Assert.Equal("0200" + "05" + "0102030405", Encode(project, "T", """{"body": "0102030405"}"""));
        Assert.Equal("0300" + "07" + "01020304050607", Encode(project, "T", """{"body": "01020304050607"}"""));
        DecodeValue(project, "T", "0300" + "07" + "01020304050607");
    }

    [Fact]
    public void ASizeCountsTheEncodedBytesOfEveryKindOfField()
    {
        var project = Project("struct: T\nfields:\n  - {name: len, type: u8, computed: \"sizeof(text) + 1\"}\n  - {name: text, type: {string: utf8, length: varuint32}}\n" +
                              "  - {name: n, type: u8}\n  - {name: items, type: \"u16[n]\"}\n  - {name: total, type: u16, computed: \"sizeof(len, text, n, items)\"}\n");
        Assert.Equal("05" + "03616263" + "02" + "01000200" + "0a00", Encode(project, "T", """{"text": "abc", "n": 2, "items": [1, 2]}"""));
    }

    [Fact]
    public void AbsentFieldsCountZeroBytes()
    {
        var project = Project("struct: T\nfields:\n  - flag: bool\n  - {name: extra, type: u32, if: flag}\n  - {name: size, type: u8, computed: \"sizeof(flag, extra)\", verify: strict}\n" +
                              "  - {name: crc, type: u32, computed: \"crc32(extra)\", verify: strict}\n");
        Assert.Equal("00" + "01" + "00000000", Encode(project, "T", """{"flag": false}"""));
        var present = "01" + "01000000" + "05" + Hex.Format(BitConverter.GetBytes(Crc32.Compute(Hex.Parse("01000000"))));
        Assert.Equal(present, Encode(project, "T", """{"flag": true, "extra": 1}"""));
        DecodeValue(project, "T", present);
        DecodeValue(project, "T", "00" + "01" + "00000000");
    }

    [Fact]
    public void ConstantsAndComputedFieldsAreEncodedBeforeTheyAreCounted()
    {
        var project = Project("struct: T\nfields:\n  - {name: magic, type: u16be, const: 0xCAFE}\n  - {name: n, type: u8}\n  - {name: count, type: u16, computed: \"n * 2\"}\n" +
                              "  - {name: size, type: u8, computed: \"sizeof(magic, count)\"}\n  - {name: crc, type: u32, computed: \"crc32(magic, n, count)\", verify: strict}\n");
        var hex = Encode(project, "T", """{"n": 5}""");
        var bytes = Hex.Parse(hex);
        Assert.Equal("cafe" + "05" + "0a00" + "04", hex[..12]);
        Assert.Equal(Crc32.Compute(Hex.Parse("cafe050a00")), BitConverter.ToUInt32(bytes, 6));
        DecodeValue(project, "T", hex);
    }

    [Fact]
    public void ParametersAndNestedStructsWork()
    {
        var project = Project("struct: Inner\nparams: {count: u8}\nfields:\n  - {name: items, type: \"u8[count]\"}\n  - {name: size, type: u16, computed: \"sizeof(items)\", verify: strict}\n",
            "struct: T\nfields:\n  - n: u8\n  - {name: inner, type: \"Inner(n)\"}\n  - {name: crc, type: u32, computed: \"crc32(n, inner)\", verify: strict}\n");
        var hex = Encode(project, "T", """{"n": 3, "inner": {"items": [7, 8, 9]}}""");
        Assert.StartsWith("03" + "070809" + "0300", hex);
        Assert.Equal(Crc32.Compute(Hex.Parse("03" + "070809" + "0300")), BitConverter.ToUInt32(Hex.Parse(hex), 6));
        DecodeValue(project, "T", hex);
    }

    [Fact]
    public void AWrongChecksumIsAnErrorForStrictAndAWarningForWarn()
    {
        var strict = Project("struct: T\nfields:\n  - {name: data, type: \"bytes[9]\"}\n  - {name: crc, type: u32, computed: \"crc32(data)\", verify: strict}\n");
        var badCrc = 0x4B4F3927u;
        var bad = "313233343536373839" + Hex.Format(BitConverter.GetBytes(badCrc));
        var failed = Decode(strict, "T", bad);
        Assert.False(failed.Success);
        Assert.Contains($"crc is {badCrc}, but crc32(data) is 3421780262", string.Join("\n", failed.Diagnostics));
        Assert.Contains(failed.Diagnostics, d => d.Path == "crc");

        var warn = Project("struct: T\nfields:\n  - {name: data, type: \"bytes[9]\"}\n  - {name: crc, type: u32, computed: \"crc32(data)\", verify: warn}\n");
        var warned = Decode(warn, "T", bad);
        Assert.True(warned.Success, string.Join("\n", warned.Diagnostics));
        Assert.Contains(warned.Diagnostics, d => d.Severity == Severity.Warning && d.Path == "crc" && d.Message.Contains("crc32(data) is 3421780262", StringComparison.Ordinal));
        Assert.Equal((long)badCrc, (long)warned.Value!["crc"]!);

        var none = Project("struct: T\nfields:\n  - {name: data, type: \"bytes[9]\"}\n  - {name: crc, type: u32, computed: \"crc32(data)\"}\n");
        var plain = Decode(none, "T", bad);
        Assert.True(plain.Success);
        Assert.DoesNotContain(plain.Diagnostics, d => d.Severity == Severity.Warning);
    }

    [Fact]
    public void AWrongSizeIsFoundWhileDecoding()
    {
        var project = Project("struct: T\nfields:\n  - {name: size, type: u8, computed: \"sizeof(text)\", verify: strict}\n  - {name: text, type: {string: utf8, length: u8}}\n");
        Assert.Equal("04" + "03616263", Encode(project, "T", """{"text": "abc"}"""));
        DecodeValue(project, "T", "04" + "03616263");
        var result = Decode(project, "T", "05" + "03616263");
        Assert.False(result.Success);
        Assert.Contains("size is 5, but sizeof(text) is 4", string.Join("\n", result.Diagnostics));
        Assert.Contains("At offset 0:", string.Join("\n", result.Diagnostics));
    }

    [Fact]
    public void VerifyingUsesTheValuesReadForOtherComputedFields()
    {
        var project = Project("struct: T\nfields:\n  - {name: a, type: u8}\n  - {name: b, type: u8, computed: \"a + 1\"}\n  - {name: crc, type: u32, computed: \"crc32(a, b)\", verify: strict}\n");
        // b is wrong on the wire, and the checksum is that of the bytes as they are on the wire: nothing of b is verified.
        var crc = Crc32.Compute([7, 9]);
        var hex = "0709" + Hex.Format(BitConverter.GetBytes(crc));
        Assert.True(Decode(project, "T", hex).Success);
    }

    [Fact]
    public void VerifyingChecksFieldsThatAreThere()
    {
        var project = Project("struct: T\nfields:\n  - flag: bool\n  - {name: extra, type: u8, if: flag}\n  - {name: crc, type: u32, computed: \"crc32(extra)\", verify: strict, if: flag}\n");
        Assert.True(Decode(project, "T", "00").Success);
        Assert.Equal("00", Encode(project, "T", """{"flag": false}"""));
        var good = Encode(project, "T", """{"flag": true, "extra": 5}""");
        Assert.True(Decode(project, "T", good).Success);
        Assert.False(Decode(project, "T", good[..^2] + (good.EndsWith("00", StringComparison.Ordinal) ? "01" : "00")).Success);
    }

    [Fact]
    public void AnUnrelatedGivenValueOfAComputedFieldIsReplaced()
    {
        var project = Project("struct: T\nfields:\n  - {name: data, type: \"bytes[9]\"}\n  - {name: crc, type: u32be, computed: \"crc32(data)\"}\n");
        Assert.Equal("313233343536373839" + "cbf43926", Encode(project, "T", """{"data": "313233343536373839", "crc": 5}"""));
    }

    [Fact]
    public void ASizeThatDependsOnItselfWithoutAFixedSizeIsAnErrorWhileEncoding()
    {
        // The validator reports this; evaluating it directly says why too.
        var parsed = DslReader.Read("struct: T\nfields:\n  - {name: size, type: varuint32, computed: \"sizeof(size, body)\"}\n  - {name: body, type: \"bytes[3]\"}\n", "t.yaml", [])!;
        var project = FormatProject.InMemory([parsed]);
        var error = EncodeError(project, "T", """{"body": "010203"}""");
        Assert.Contains("which has no fixed size", error);
    }

    [Fact]
    public void DefaultAndRandomValuesSkipComputedFields()
    {
        var project = Project("struct: T\nfields:\n  - n: u8\n  - {name: data, type: \"u8[n]\"}\n  - {name: size, type: u16, computed: \"sizeof(n, data)\", verify: strict}\n  - {name: crc, type: u32, computed: \"crc32(n, data)\", verify: strict}\n");
        Assert.Equal("""{"n":0,"data":[]}""", new DefaultValues(project).Generate(new NamedRef("T"))!.ToJsonString());
        Assert.All(Simulator.Fuzz(project, [project.Find("T")!], 7, 100), r => Assert.True(r.Success, string.Join("\n", r.Diagnostics)));
    }

    // ------------------------------------------------------------------ the DSL

    [Fact]
    public void VerifyReadsAndWritesBack()
    {
        var yaml = "struct: T\nfields:\n  - a: u8\n  - {name: crc, type: u32, computed: \"crc32(a)\", verify: strict}\n  - {name: size, type: u8, computed: \"sizeof(a, crc)\", verify: warn}\n";
        var definition = Assert.IsType<StructDef>(DslReader.Read(yaml, "t.yaml", [])!);
        Assert.Equal(PaddingCheck.Strict, definition.Fields[1].Verify);
        Assert.Equal(PaddingCheck.Warn, definition.Fields[2].Verify);
        Assert.Null(definition.Fields[0].Verify);
        var text = DslWriter.Write(definition);
        Assert.Contains("verify: strict", text);
        Assert.Contains("verify: warn", text);
        Assert.Equal(text, DslWriter.Write(DslReader.Read(text, "t.yaml", [])!));
    }

    [Theory]
    [InlineData("  - {name: a, type: u8, verify: strict}\n", "'verify' needs a 'computed' field")]
    [InlineData("  - {name: a, type: u8, computed: \"1\", verify: ignore}\n", "'verify' is warn or strict")]
    [InlineData("  - {name: a, type: u8, computed: \"1\", verify: sometimes}\n", "Unknown check 'sometimes'")]
    public void VerifyNeedsAComputedFieldAndWarnOrStrict(string field, string message)
    {
        var diagnostics = new DiagnosticBag();
        Assert.Null(DslReader.Read("struct: T\nfields:\n" + field, "t.yaml", diagnostics));
        Assert.Contains(diagnostics, d => d.Message.Contains(message, StringComparison.Ordinal));
    }

    [Fact]
    public void FieldsWithVerifyAreNotWrittenInTheShortForm()
    {
        var definition = DslReader.Read("struct: T\nfields:\n  - a: u8\n  - {name: b, type: u8, computed: \"a\", verify: warn}\n", "t.yaml", [])!;
        Assert.Contains("computed: a", DslWriter.Write(definition));
        var copy = DslReader.Read(DslWriter.Write(definition), "t.yaml", [])!;
        Assert.Equal(PaddingCheck.Warn, ((StructDef)copy).Fields[1].Verify);
    }

    // ------------------------------------------------------------------ validation

    [Theory]
    [InlineData("  - a: u8\n  - {name: b, type: u8, computed: \"sizeof(nothing)\"}\n", "uses 'nothing', which is not an earlier field")]
    [InlineData("  - a: u8\n  - {name: b, type: u8, if: \"sizeof(a) > 0\"}\n", "sizeof() can only be used in the expression of a computed field")]
    [InlineData("  - a: u8\n  - {name: b, type: \"u8[sizeof(a)]\"}\n", "sizeof() can only be used in the expression of a computed field")]
    [InlineData("  - a: u8\n  - {name: b, type: \"u8[crc32(a)]\"}\n", "crc32() can only be used in the expression of a computed field")]
    [InlineData("  - a: u8\n  - {name: pad, type: {align: 4}}\n  - {name: b, type: u8, computed: \"sizeof(a, pad)\"}\n", "uses 'pad', which is an align field")]
    [InlineData("  - a: u8\n  - {name: b, type: u8, computed: \"sizeof(a + 1)\"}\n", "sizeof() takes the names of fields, not '(a + 1)'")]
    [InlineData("  - a: u8\n  - {name: b, type: u32, computed: \"crc32(a.x)\"}\n", "crc32() takes the names of fields")]
    [InlineData("  - a: u8\n  - {name: b, type: varuint32, computed: \"sizeof(a, b)\"}\n", "sizeof() includes 'b', the field it is calculated for, which has no fixed size")]
    [InlineData("  - a: u8\n  - {name: b, type: u32, computed: \"crc32(a, b)\"}\n", "crc32() can't include 'b', the field it is calculated for")]
    [InlineData("  - a: u8\n  - {name: b, type: i32, computed: \"crc32(a)\"}\n", "crc32() gives 0 to 4294967295, which doesn't fit i32")]
    [InlineData("  - a: u8\n  - {name: b, type: u16, computed: \"crc32(a)\"}\n", "which doesn't fit u16")]
    [InlineData("  - a: u8\n  - {name: b, type: f64, computed: \"crc32(a)\"}\n", "which doesn't fit f64")]
    [InlineData("  - a: u8\n  - {name: b, type: u8, computed: \"sizeof()\"}\n", "sizeof needs at least 1 argument")]
    [InlineData("  - a: u8\n  - {name: x, type: u8, computed: \"sizeof(y)\"}\n  - {name: y, type: u8, computed: \"sizeof(x) + 1\"}\n", "Computed field 'y' is used before it is calculated")]
    [InlineData("  - a: u8\n  - {name: x, type: u32, computed: \"crc32(a, y)\"}\n  - {name: y, type: u8, computed: \"a\"}\n", "Computed field 'y' is used before it is calculated")]
    public void SizeAndChecksumExpressionsAreValidated(string fields, string message)
    {
        var errors = ValidationErrors("struct: T\nfields:\n" + fields);
        Assert.Contains(errors, e => e.Contains(message, StringComparison.Ordinal));
    }

    [Fact]
    public void EarlierComputedFieldsAndLaterStoredFieldsAreAccepted()
    {
        // Only a computed field after the field is a problem; stored fields can be anywhere, as the first example of the docs shows.
        Assert.Empty(ValidationErrors("struct: T\nfields:\n  - a: u8\n  - {name: x, type: u8, computed: \"sizeof(a, y)\"}\n  - y: u8\n" +
                                      "  - {name: z, type: u8, computed: \"sizeof(x, y)\"}\n"));
    }

    [Fact]
    public void ParametersAreNotOnTheWire()
    {
        var errors = ValidationErrors("struct: T\nparams: {p: u8}\nfields:\n  - a: u8\n  - {name: b, type: u8, computed: \"sizeof(a, p)\"}\n");
        Assert.Contains(errors, e => e.Contains("sizeof() names 'p', which is a parameter and not on the wire", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("u32")]
    [InlineData("u32be")]
    [InlineData("u40")]
    [InlineData("u64")]
    [InlineData("i40")]
    [InlineData("i64")]
    [InlineData("varuint32")]
    [InlineData("varuint64")]
    [InlineData("zigzag64")]
    public void ChecksumsFitWideEnoughIntegers(string type)
    {
        Assert.Empty(ValidationErrors($"struct: T\nfields:\n  - a: u8\n  - {{name: b, type: {type}, computed: \"crc32(a)\", verify: strict}}\n"));
    }

    [Theory]
    [InlineData("i32")]
    [InlineData("varint32")]
    [InlineData("zigzag32")]
    [InlineData("u16")]
    [InlineData("bool")]
    public void ChecksumsDontFitNarrowIntegers(string type)
    {
        Assert.Contains(ValidationErrors($"struct: T\nfields:\n  - a: u8\n  - {{name: b, type: {type}, computed: \"crc32(a)\"}}\n"),
            e => e.Contains("crc32() gives 0 to 4294967295", StringComparison.Ordinal));
    }

    [Fact]
    public void AChecksumInsideAnotherExpressionHasNoRangeRule()
    {
        Assert.Empty(ValidationErrors("struct: T\nfields:\n  - a: u8\n  - {name: b, type: u8, computed: \"crc32(a) & 255\"}\n"));
        Assert.Empty(ValidationErrors("struct: T\nfields:\n  - a: u8\n  - {name: b, type: i32, computed: \"sizeof(a) + 1\"}\n"));
    }

    [Fact]
    public void ASizeThatIncludesItselfNeedsAFixedSize()
    {
        Assert.Empty(ValidationErrors("struct: Pair\nfields:\n  - x: u16\n  - y: u16\n", "struct: T\nfields:\n  - {name: size, type: Pair, computed: \"sizeof(size)\"}\n"));
        Assert.Empty(ValidationErrors("enum: E\ntype: u16\nvalues: {a: 1}\n", "struct: T\nfields:\n  - {name: size, type: E, computed: \"sizeof(size)\"}\n"));
        Assert.Contains(ValidationErrors("struct: T\nfields:\n  - {name: size, type: varint32, computed: \"sizeof(size)\"}\n  - body: u8\n"), e => e.Contains("which has no fixed size"));
        Assert.Contains(ValidationErrors("struct: T\nfields:\n  - {name: size, type: u8?, computed: \"sizeof(size)\"}\n"), e => e.Contains("which has no fixed size"));
    }

    [Fact]
    public void FixedWireSizesAreKnownForFixedTypes()
    {
        var project = Project("struct: Pair\nfields:\n  - x: u16\n  - y: i24\n", "struct: Cond\nfields:\n  - f: bool\n  - {name: x, type: u8, if: f}\n",
            "enum: E\ntype: u32\nvalues: {a: 1}\n", "bitfield: B\ntype: u16\nfields:\n  - {name: lo, bits: 8}\n  - {name: hi, bits: 8}\n", "alias: Al\ntype: Pair\n");
        long? Size(string type) => project.FixedWireSize(DslReader.ReadType(type));
        Assert.Equal(5, Size("Pair"));
        Assert.Equal(5, Size("Al"));
        Assert.Equal(4, Size("E"));
        Assert.Equal(1, Size("{type: E, as: u8}"));
        Assert.Equal(2, Size("B"));
        Assert.Equal(16, Size("uuid"));
        Assert.Equal(8, Size("{fixed: i64, fraction: 8}"));
        Assert.Equal(12, Size("{array: u16, length: 6}"));
        Assert.Equal(10, Size("{array: Pair, length: 2}"));
        Assert.Equal(7, Size("bytes[7]"));
        Assert.Equal(10, Size("{sized: Pair, length: 10}"));
        Assert.Null(Size("varuint32"));
        Assert.Null(Size("string"));
        Assert.Null(Size("bytes"));
        Assert.Null(Size("Cond"));
        Assert.Null(Size("u8?"));
        Assert.Null(Size("u8[u8]"));
    }

    // ------------------------------------------------------------------ generated code

    public static TheoryData<string> Generators => ["csharp", "csharp-stream", "java-stream"];

    private static FormatProject DiskProject(params (string File, string Text)[] types)
    {
        var directory = TestPaths.NewTempDirectory();
        ProjectTemplate.Create(directory, "p");
        foreach (var (file, text) in types) File.WriteAllText(Path.Combine(directory, "types", file), text);
        File.WriteAllText(Path.Combine(directory, "tests", "tests.yaml"), "[]\n");
        var project = FormatProject.Load(directory);
        Assert.False(project.Diagnostics.HasErrors, string.Join("\n", project.Diagnostics));
        return project;
    }

    private static readonly (string, string)[] MeasuredTypes =
    [
        ("Inner.yaml", "struct: Inner\nfields:\n  - a: u8\n  - b: u16\n  - {name: crc, type: u32, computed: \"crc32(a, b)\", verify: strict}\n"),
        ("Counted.yaml", "struct: Counted\nparams: {count: u8}\nfields:\n  - {name: items, type: \"u8[count]\"}\n  - {name: size, type: u16, computed: \"sizeof(items)\", verify: strict}\n"),
        ("Mode.yaml", "enum: Mode\ntype: u8\nvalues:\n  a: 1\n  b: 2\n"),
        ("Measured.yaml", "struct: Measured\nfields:\n" +
                          "  - {name: magic, type: u16be, const: 0xCAFE}\n" +
                          "  - n: u8\n  - {name: items, type: \"u16[n]\"}\n  - {name: text, type: {string: utf8, length: u8}}\n  - flag: bool\n" +
                          "  - {name: extra, type: u32, if: flag}\n  - {name: maybe, type: \"u8?\"}\n  - mode: Mode\n  - {name: inner, type: Inner}\n" +
                          "  - {name: counted, type: \"Counted(n)\"}\n" +
                          "  - {name: size, type: u32, computed: \"sizeof(items, text) + sizeof(extra) * 2\", verify: strict}\n" +
                          "  - {name: crc, type: u32, computed: \"crc32(items, text, extra, maybe, mode, inner, counted)\", verify: strict}\n" +
                          "  - {name: crcAgain, type: u32, computed: \"crc32(magic, size, crc) + crc32(items) % 7\", verify: strict}\n" +
                          "  - {name: wide, type: u64, computed: \"crc32(n, flag)\", verify: strict}\n" +
                          "  - {name: signed, type: i64, computed: \"crc32(text)\", verify: warn}\n" +
                          "  - {name: small, type: u8, computed: \"sizeof(n) + sizeof(magic) + len(items)\", verify: strict}\n" +
                          "  - {name: blocks, type: i32, computed: \"(sizeof(blocks, items) + 511) / 512\", verify: strict}\n" +
                          "  - {name: halfBlocks, type: u16, computed: \"(sizeof(halfBlocks, text, extra) + 1) / 2\", verify: strict, if: flag}\n" +
                          "  - {name: condSize, type: u16, computed: \"sizeof(n, text) + 3\", if: flag}\n" +
                          "  - {name: condCheck, type: u32, computed: \"crc32(condSize, n) + sizeof(condSize, n)\", verify: strict}\n" +
                          "  - {name: varSize, type: varuint32, computed: \"sizeof(n, items) * 300\", verify: strict}\n" +
                          "  - {name: plus, type: u16, computed: \"n + len(text)\", verify: strict}\n" +
                          "  - {name: unchecked, type: u32, computed: \"crc32(items)\"}\n"),
    ];

    [Theory]
    [MemberData(nameof(Generators))]
    public void ComputedSizeAndCrcMatchTheSimulator(string generator)
    {
        CodegenTests.AssertMatchesSimulator(DiskProject(MeasuredTypes), generator, 80);
    }

    [Theory]
    [MemberData(nameof(CodegenTests.JavaVariants), MemberType = typeof(CodegenTests))]
    public void ComputedSizeAndCrcFollowTheJavaOptions(string unsigned, string collections)
    {
        CodegenTests.AssertMatchesSimulator(DiskProject(MeasuredTypes), "java-stream", 30,
            new JsonObject { ["unsigned"] = unsigned, ["collections"] = collections });
    }

    [Fact]
    public void ComputedSizeAndCrcFollowTheWidenedJavaOption()
    {
        CodegenTests.AssertMatchesSimulator(DiskProject(MeasuredTypes), "java-stream", 30, new JsonObject { ["unsigned"] = "widen", ["collections"] = "list" });
    }

    [Fact]
    public void ComputedSizeAndCrcWorkInJavaRecords()
    {
        CodegenTests.AssertMatchesSimulator(DiskProject(MeasuredTypes), "java-stream", 30, new JsonObject { ["records"] = true });
        CodegenTests.AssertMatchesSimulator(DiskProject(MeasuredTypes), "java-stream", 30, new JsonObject { ["records"] = true, ["unsigned"] = "signed", ["collections"] = "array" });
    }

    [Fact]
    public void GeneratedCodeUsesTheChecksumClassesOfTheTarget()
    {
        var project = DiskProject(MeasuredTypes);
        string Code(string generator, JsonObject? extra = null) =>
            CodeGeneration.Generate(project, new CodegenTarget { Name = generator, Generator = generator, Output = "generated", Options = extra ?? [] }).FileOf("Measured")!.Content;

        var java = Code("java-stream");
        Assert.Contains("new java.util.zip.CRC32()", java);
        Assert.Contains(".getValue()", java);
        var span = Code("csharp");
        Assert.Contains("global::FormatStudio.Runtime.FormatCrc32.Compute(", span);
        Assert.Contains("new global::System.Buffers.ArrayBufferWriter<byte>()", span);
        var stream = Code("csharp-stream", new JsonObject { ["runtimeNamespace"] = "My.Runtime" });
        Assert.Contains("global::My.Runtime.FormatCrc32.Compute(", stream);
        Assert.Contains("new global::System.IO.MemoryStream()", stream);
        // Only strict verification is generated: no check for the warn field, one for each strict one.
        Assert.DoesNotContain("Measured.signed doesn", span);
        Assert.Contains("Measured.crc doesn", span);
        Assert.Contains("crc32(items, text, extra, maybe, mode, inner, counted)", span);
        Assert.DoesNotContain("FormatStudio.Runtime.FormatCrc32", Code("csharp").Replace("global::FormatStudio.Runtime.FormatCrc32", ""));
    }

    /// <summary>The checksum of "123456789" in bytes, and a wrong checksum or size is refused by the generated code too.</summary>
    [Theory]
    [MemberData(nameof(Generators))]
    public void GoldenBytesAndWrongChecksumsRunAgainstTheGeneratedCode(string generator)
    {
        var tools = TargetTools.Find();
        if (generator.StartsWith("java", StringComparison.Ordinal) && tools.Java == null) Assert.Skip(JavaToolchain.Missing);
        var directory = TestPaths.NewTempDirectory();
        ProjectTemplate.Create(directory, "p");
        File.WriteAllText(Path.Combine(directory, "types", "Checked.yaml"), """
            struct: Checked
            fields:
              - {name: data, type: "bytes[9]"}
              - {name: crc, type: u32, computed: "crc32(data)", verify: strict}
            """);
        File.WriteAllText(Path.Combine(directory, "types", "Blocks.yaml"), """
            struct: Blocks
            fields:
              - {name: blocks, type: i32, computed: "(sizeof(blocks, body) + 511) / 512", verify: strict}
              - {name: body, type: "bytes[8]"}
            """);
        File.WriteAllText(Path.Combine(directory, "tests", "tests.yaml"), """
            - {name: golden, type: Checked, hex: 31 32 33 34 35 36 37 38 39 26 39 f4 cb}
            - {name: golden-value, type: Checked, value: {data: "313233343536373839"}, hex: 31 32 33 34 35 36 37 38 39 26 39 f4 cb}
            - {name: wrong-crc, type: Checked, hex: 31 32 33 34 35 36 37 38 39 26 39 f4 cc, expect: {error: crc}}
            - {name: blocks, type: Blocks, hex: 01 00 00 00 01 02 03 04 05 06 07 08}
            - {name: wrong-blocks, type: Blocks, hex: 02 00 00 00 01 02 03 04 05 06 07 08, expect: {error: blocks}}
            """);
        var project = FormatProject.Load(directory);
        Assert.DoesNotContain(project.Diagnostics, d => d.Severity == Severity.Error);
        var results = TargetRunner.Run(project, CodeGeneration.FindTarget(project, generator)!, tools).ToDictionary(r => r.Case.Name);
        foreach (var name in new[] { "golden", "golden-value", "wrong-crc", "blocks", "wrong-blocks" })
            Assert.True(results[name].Passed, $"{name}: {results[name].Summary}");
    }

    [Fact]
    public void AStructWithoutSizeOrChecksumIsUnaffected()
    {
        var project = DiskProject(("Plain.yaml", "struct: Plain\nfields:\n  - a: u8\n  - {name: n, type: u8, computed: \"a + 1\"}\n"));
        foreach (var generator in new[] { "csharp", "csharp-stream", "java-stream" })
        {
            var code = CodeGeneration.Generate(project, new CodegenTarget { Name = generator, Generator = generator, Output = "generated", Options = [] }).FileOf("Plain")!.Content;
            Assert.DoesNotContain("encoded", code);
            Assert.DoesNotContain("Crc", code);
        }
    }

    [Fact]
    public void ACreatingStructInTheWrongOrderIsReported()
    {
        // A computed field can only use the computed fields before it: later ones aren't calculated yet. The validator reports it,
        // and the generator does as well for a project that was not validated.
        var yaml = "struct: Late\nfields:\n  - a: u8\n  - {name: first, type: u8, computed: \"sizeof(second)\"}\n  - {name: second, type: u8, computed: \"a\"}\n";
        Assert.Contains(ValidationErrors(yaml), e => e.Contains("Computed field 'second' is used before it is calculated", StringComparison.Ordinal));
        var project = FormatProject.InMemory([DslReader.Read(yaml, "late.yaml", [])!], new ProjectSettings { Defaults = { Endian = Endian.Little } });
        var output = CodeGeneration.Generate(project, new CodegenTarget { Name = "csharp", Generator = "csharp", Output = "generated", Options = [] });
        Assert.Contains(output.Diagnostics, d => d.Severity == Severity.Error && d.Message.Contains("Computed field 'second' is used before it is calculated", StringComparison.Ordinal));
    }
}
