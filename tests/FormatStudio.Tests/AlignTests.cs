using System.Text.Json.Nodes;
using FormatStudio.Codegen;
using FormatStudio.Dsl;
using FormatStudio.Model;
using FormatStudio.Projects;
using FormatStudio.Simulation;
using FormatStudio.Testing;

namespace FormatStudio.Tests;

/// <summary>
/// <c>align</c>, the valueless padding field: the DSL, the validator, the simulator (padding counted from the start of the
/// struct or of a field, also inside sized values and arrays) and the generated code against the simulator.
/// </summary>
public class AlignTests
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

    // ------------------------------------------------------------------ the simulator

    [Fact]
    public void PaddingGoesUpToTheNextMultipleFromTheStructStart()
    {
        var project = Project("struct: T\nfields:\n  - a: u8\n  - {name: pad, type: {align: 4}}\n  - b: u8\n");
        Assert.Equal("0100000002", Encode(project, "T", """{"a": 1, "b": 2}"""));
        Assert.Equal("""{"a":1,"b":2}""", DecodeValue(project, "T", "0100000002")!.ToJsonString());
    }

    [Theory]
    [InlineData("""{"a": 1, "b": 9}""", "01000000" + "09")]
    [InlineData("""{"a": 4294967295, "b": 9}""", "ffffffff" + "09")]
    public void AlreadyAlignedAddsNoPadding(string json, string hex)
    {
        var project = Project("struct: T\nfields:\n  - a: u32\n  - {name: pad, type: {align: 4}}\n  - b: u8\n");
        Assert.Equal(hex, Encode(project, "T", json));
        Assert.NotNull(DecodeValue(project, "T", hex));
    }

    [Theory]
    [InlineData(0, "")]
    [InlineData(1, "000000")]
    [InlineData(2, "0000")]
    [InlineData(3, "00")]
    [InlineData(4, "")]
    [InlineData(5, "000000")]
    public void EveryRemainderPadsToTheMultiple(int content, string padding)
    {
        var project = Project("struct: U\nfields:\n  - n: u8\n  - {name: data, type: \"u8[n]\"}\n  - {name: pad, type: {align: 4, from: data}}\n  - end: u8\n");
        var items = string.Join(",", Enumerable.Repeat("7", content));
        var hex = content.ToString("x2") + string.Concat(Enumerable.Repeat("07", content)) + padding + "ff";
        Assert.Equal(hex, Encode(project, "U", $$"""{"n": {{content}}, "data": [{{items}}], "end": 255}"""));
        Assert.Equal(content, DecodeValue(project, "U", hex)!["data"]!.AsArray().Count);
    }

    [Fact]
    public void PaddingCountsFromTheNamedField()
    {
        var project = Project("struct: T\nfields:\n  - x: u8\n  - a: u16\n  - {name: pad, type: {align: 4, from: a}}\n  - b: u8\n");
        Assert.Equal("0103020000" + "05", Encode(project, "T", """{"x": 1, "a": 515, "b": 5}"""));
        Assert.Equal("""{"x":1,"a":515,"b":5}""", DecodeValue(project, "T", "010302000005")!.ToJsonString());
    }

    [Fact]
    public void SeveralAlignFieldsMayShareAFromField()
    {
        var project = Project("struct: T\nfields:\n  - a: u8\n  - b: u8\n  - {name: p1, type: {align: 4, from: b}}\n  - c: u8\n  - {name: p2, type: {align: 4, from: b}}\n  - d: u8\n  - {name: p3, type: {align: 8}}\n");
        // b starts at 1: p1 pads 2..4, c is at 5, p2 pads 6..8 (the content from b is 5 bytes), d is at 9, p3 pads 10..15 (from the struct start).
        var hex = "01" + "02" + "000000" + "03" + "000000" + "04" + "000000000000";
        Assert.Equal(hex, Encode(project, "T", """{"a": 1, "b": 2, "c": 3, "d": 4}"""));
        Assert.Equal("""{"a":1,"b":2,"c":3,"d":4}""", DecodeValue(project, "T", hex)!.ToJsonString());
    }

    [Fact]
    public void ThePatternRepeatsFromTheStartOfThePadding()
    {
        var project = Project("struct: T\nfields:\n  - a: u8\n  - {name: pad, type: {align: 8, fill: 0xdead}}\n  - b: u8\n",
            "struct: U\nfields:\n  - a: u8\n  - {name: pad, type: {align: 4, fill: 0xff}}\n  - b: u8\n");
        Assert.Equal("01" + "deaddeaddead" + "de" + "09", Encode(project, "T", """{"a": 1, "b": 9}"""));
        Assert.Equal("01ffffff" + "09", Encode(project, "U", """{"a": 1, "b": 9}"""));
        Assert.Equal("""{"a":1,"b":9}""", DecodeValue(project, "U", "01ffffff09")!.ToJsonString());
    }

    [Fact]
    public void AlignCountsFromTheStartOfAStructInsideASizedValue()
    {
        // The inner struct starts at offset 2 of the data: its padding is counted from there, not from the stream start.
        var project = Project("struct: Inner\nfields:\n  - a: u8\n  - {name: pad, type: {align: 4}}\n  - b: u8\n",
            "struct: Outer\nfields:\n  - x: u8\n  - {name: s, type: {sized: Inner, length: u8}}\n  - y: u8\n");
        Assert.Equal("09" + "05" + "0100000002" + "07", Encode(project, "Outer", """{"x": 9, "s": {"a": 1, "b": 2}, "y": 7}"""));
        Assert.Equal("""{"x":9,"s":{"a":1,"b":2},"y":7}""", DecodeValue(project, "Outer", "09050100000002" + "07")!.ToJsonString());
    }

    [Fact]
    public void EachArrayElementCountsFromItsOwnStart()
    {
        var project = Project("struct: Item\nfields:\n  - a: u8\n  - {name: pad, type: {align: 4}}\n  - b: u8\n",
            "struct: List\nfields:\n  - first: u8\n  - {name: items, type: \"Item[2]\"}\n  - {name: more, type: \"Item[u8]\"}\n");
        var hex = Encode(project, "List", """{"first": 5, "items": [{"a": 1, "b": 2}, {"a": 3, "b": 4}], "more": [{"a": 6, "b": 7}]}""");
        Assert.Equal("05" + "0100000002" + "0300000004" + "01" + "0600000007", hex);
        Assert.Equal(2, DecodeValue(project, "List", hex)!["items"]!.AsArray().Count);
    }

    [Fact]
    public void AnAlignFieldHasNoValue()
    {
        var project = Project("struct: T\nfields:\n  - a: u8\n  - {name: pad, type: {align: 4}}\n  - b: u8\n");
        var value = DecodeValue(project, "T", "0100000002")!.AsObject();
        Assert.Equal(["a", "b"], value.Select(p => p.Key).ToArray());

        var encoded = new Codec(project).Encode("T", JsonNode.Parse("""{"a": 1, "pad": "ff", "b": 2}"""));
        Assert.True(encoded.Success);
        Assert.Equal("0100000002", Hex.Format(encoded.Bytes));
        Assert.Contains(encoded.Diagnostics, d => d.Severity == Severity.Warning && d.Message.Contains("no value", StringComparison.Ordinal));

        Assert.Equal("""{"a":0,"b":0}""", new DefaultValues(project).Generate(new NamedRef("T"))!.ToJsonString());
        for (var seed = 0; seed < 20; seed++)
            Assert.DoesNotContain("pad", new RandomValues(project, seed).Generate(new NamedRef("T"))!.AsObject().Select(p => p.Key));
    }

    [Fact]
    public void ThePaddingIsAPaddingNodeOfTheSpanTree()
    {
        var project = Project("struct: T\nfields:\n  - a: u8\n  - {name: pad, type: {align: 4}}\n  - b: u8\n  - {name: pad2, type: {align: 4}}\n");
        var result = Decode(project, "T", "0100000002000000");
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        var pad = Assert.Single(result.Root.Children, c => c.Name == "pad");
        Assert.Equal((1, 3), (pad.Offset, pad.Length));
        Assert.Equal("000000", pad.Display);
        var pad2 = Assert.Single(result.Root.Children, c => c.Name == "pad2");
        Assert.Equal((5, 3), (pad2.Offset, pad2.Length));
    }

    [Fact]
    public void ConditionalAlignFieldsArePaddedOnlyWhenPresent()
    {
        var project = Project("struct: T\nfields:\n  - flag: bool\n  - {name: pad, type: {align: 4}, if: flag}\n  - b: u8\n");
        Assert.Equal("01" + "000000" + "05", Encode(project, "T", """{"flag": true, "b": 5}"""));
        Assert.Equal("00" + "05", Encode(project, "T", """{"flag": false, "b": 5}"""));
        Assert.Equal("""{"flag":false,"b":5}""", DecodeValue(project, "T", "0005")!.ToJsonString());
    }

    [Fact]
    public void TheContentLimitIsChecked()
    {
        var project = Project("struct: T\nfields:\n  - a: u32\n  - {name: pad, type: {align: 8, max: 4}}\n  - b: u8\n",
            "struct: U\nfields:\n  - a: u32\n  - c: u8\n  - {name: pad, type: {align: 8, max: 4}}\n");
        Assert.Equal("01000000" + "00000000" + "02", Encode(project, "T", """{"a": 1, "b": 2}"""));
        var error = EncodeError(project, "U", """{"a": 1, "c": 2}""");
        Assert.Contains("content is 5 bytes, but the region can have at most 4", error);

        var decoded = Decode(project, "U", "010000000200000000");
        Assert.False(decoded.Success);
        Assert.Contains("content is 5 bytes, but the region can have at most 4", string.Join("\n", decoded.Diagnostics));
    }

    [Theory]
    [InlineData("strict", true, 0)]
    [InlineData("warn", false, 1)]
    [InlineData("ignore", false, 0)]
    public void ForeignPaddingFollowsTheCheck(string check, bool fails, int warnings)
    {
        var project = Project($"struct: T\nfields:\n  - a: u8\n  - {{name: pad, type: {{align: 4, check: {check}}}}}\n  - b: u8\n");
        var result = Decode(project, "T", "0100010002");
        Assert.Equal(fails, !result.Success);
        Assert.Equal(warnings, result.Diagnostics.Count(d => d.Severity == Severity.Warning));
        if (fails) Assert.Contains("Byte 0x01 in the padding", string.Join("\n", result.Diagnostics));
        else Assert.Equal("""{"a":1,"b":2}""", result.Value!.ToJsonString());
    }

    [Fact]
    public void TheProjectDefaultCheckApplies()
    {
        var project = FormatProject.InMemory([DslReader.Read("struct: T\nfields:\n  - a: u8\n  - {name: pad, type: {align: 4}}\n  - b: u8\n", "t.yaml", [])!],
            new ProjectSettings { Defaults = { Check = PaddingCheck.Strict } });
        Assert.False(Decode(project, "T", "0100010002").Success);
        Assert.True(Decode(project, "T", "0100000002").Success);
    }

    [Fact]
    public void ShortDataFailsInThePadding()
    {
        var project = Project("struct: T\nfields:\n  - a: u8\n  - {name: pad, type: {align: 4}}\n");
        var result = Decode(project, "T", "010000");
        Assert.False(result.Success);
        Assert.Contains("Needs 3 bytes", string.Join("\n", result.Diagnostics));
    }

    // ------------------------------------------------------------------ the DSL

    [Theory]
    [InlineData("{align: 512}")]
    [InlineData("{align: 8, from: header, fill: 0xff, check: strict}")]
    [InlineData("{align: 4096, check: ignore, max: 4096}")]
    [InlineData("{align: 4, fill: 0xdead, check: warn}")]
    public void AlignTypesReadAndWriteBack(string text)
    {
        var type = DslReader.ReadType(text);
        Assert.IsType<AlignRef>(type);
        var written = DslWriter.FormatType(type);
        Assert.Equal(written, DslWriter.FormatType(DslReader.ReadType(written)));
        Assert.Equal(type, DslReader.ReadType(DslWriter.FormatType(type)));
    }

    [Fact]
    public void AlignHasNoShortForm()
    {
        Assert.Null(TypeExpressions.TryFormat(new AlignRef(4)));
        Assert.Equal("{align: 4}", DslWriter.FormatType(new AlignRef(4)));
    }

    [Fact]
    public void AlignFieldsSurviveTheDefinitionWriter()
    {
        var definition = DslReader.Read("struct: T\nfields:\n  - a: u8\n  - {name: pad, type: {align: 4, from: a, fill: zero, check: strict, max: 3}, if: \"a > 0\"}\n  - b: u8\n", "t.yaml", [])!;
        var text = DslWriter.Write(definition);
        Assert.Equal(text, DslWriter.Write(DslReader.Read(text, "t.yaml", [])!));
        var field = Assert.IsType<StructDef>(definition).Fields[1];
        Assert.Equal(new AlignRef(4, "a", "00", PaddingCheck.Strict, 3), field.Type);
        Assert.False(field.HasValue);
        Assert.False(field.IsInput);
    }

    [Fact]
    public void OtherTypeMappingsStillParse()
    {
        Assert.Equal(new StringRef(StringEncoding.Utf8, LengthSpec.Default, Max: 5), DslReader.ReadType("{string: utf8, max: 5}"));
        var sized = Assert.IsType<SizedRef>(DslReader.ReadType("{sized: Foo, length: 8, fill: zero}"));
        Assert.Equal("00", sized.Fill);
        Assert.Equal(new SizedRef(new NamedRef("Foo"), new LengthSpec(LengthKind.Fixed, Fixed: 8), "ff", PaddingCheck.Strict),
            DslReader.ReadType("{sized: Foo, length: 8, fill: 0xff, check: strict}"));
        Assert.IsType<NativeRef>(DslReader.ReadType("{nbt: java-network}"));
        Assert.Equal(new NamedRef("align"), TypeExpressions.Parse("align"));
    }

    [Fact]
    public void AlignWithOtherKindsOfTypeIsAnError()
    {
        Assert.Throws<FormatDefinitionException>(() => DslReader.ReadType("{align: 4, array: u8}"));
        Assert.Throws<FormatDefinitionException>(() => DslReader.ReadType("{align: four}"));
        Assert.Throws<FormatDefinitionException>(() => DslReader.ReadType("{align: 4, fill: 300}"));
        Assert.Throws<FormatDefinitionException>(() => DslReader.ReadType("{align: 4294967300}"));
        Assert.Throws<FormatDefinitionException>(() => DslReader.ReadType("{align: 4, max: 4294967297}"));
        Assert.Throws<FormatDefinitionException>(() => DslReader.ReadType("{align: -4294967292}"));
    }

    // ------------------------------------------------------------------ validation

    [Theory]
    [InlineData("  - a: u8\n  - {name: pad, type: {align: 1}}\n", "align 1 is not in 2 to 1048576")]
    [InlineData("  - a: u8\n  - {name: pad, type: {align: 2000000}}\n", "align 2000000 is not in 2 to 1048576")]
    [InlineData("  - {name: pad, type: {align: 4, from: later}}\n  - later: u8\n", "'later', which is not an earlier field")]
    [InlineData("  - {name: pad, type: {align: 4, from: nothing}}\n", "'nothing', which is not an earlier field")]
    [InlineData("  - a: u8\n  - {name: p1, type: {align: 4}}\n  - {name: p2, type: {align: 4, from: p1}}\n", "'p1', which is an align field itself")]
    [InlineData("  - a: u8\n  - {name: pad, type: {align: 4, from: pad}}\n", "'pad', which is not an earlier field")]
    [InlineData("  - f: bool\n  - {name: a, type: u8, if: f}\n  - {name: pad, type: {align: 4, from: a}}\n", "'a', which is conditional")]
    [InlineData("  - a: u8\n  - {name: pad, type: {align: 4, max: -1}}\n", "max of align can't be negative")]
    [InlineData("  - a: u8\n  - {name: pad, type: {align: 4}, const: 0}\n", "An align field has no value, so 'const' can't be used")]
    [InlineData("  - a: u8\n  - {name: pad, type: {align: 4}, computed: \"a\", default: 1, min: 0}\n", "'computed', 'default', 'min' can't be used")]
    [InlineData("  - a: u8\n  - {name: pad, type: {align: 4}}\n  - {name: x, type: u8, if: \"pad == 0\"}\n", "uses 'pad', which is an align field and has no value")]
    [InlineData("  - a: u8\n  - {name: x, type: u8, computed: \"pad\"}\n  - {name: pad, type: {align: 4}}\n", "uses 'pad', which is an align field and has no value")]
    [InlineData("  - {name: items, type: {array: {align: 4}, length: u8}}\n", "align has no value, so it can only be the type of a struct field")]
    [InlineData("  - {name: o, type: {optional: {align: 4}}}\n", "align has no value, so it can only be the type of a struct field")]
    [InlineData("  - {name: s, type: {sized: {align: 4}, length: 8}}\n", "align has no value, so it can only be the type of a struct field")]
    [InlineData("  - {name: m, type: {map: {key: u8, value: {align: 4}}}}\n", "align has no value, so it can only be the type of a struct field")]
    public void AlignFieldsAreValidated(string fields, string message)
    {
        var errors = ValidationErrors("struct: T\nfields:\n" + fields);
        Assert.Contains(errors, e => e.Contains(message, StringComparison.Ordinal));
    }

    [Fact]
    public void FieldModifiersDontApplyToAlign()
    {
        var diagnostics = new DiagnosticBag();
        Assert.Null(DslReader.Read("struct: T\nfields:\n  - {name: pad, type: {align: 4}, length: 2}\n", "t.yaml", diagnostics));
        Assert.Contains(diagnostics, d => d.Message.Contains("don't apply to type align(4)", StringComparison.Ordinal));
    }

    [Fact]
    public void AnAliasOfAlignIsAnError()
    {
        var errors = ValidationErrors("alias: Pad\ntype: {align: 4}\n", "struct: T\nfields:\n  - a: u8\n  - b: Pad\n");
        Assert.Contains(errors, e => e.Contains("align has no value", StringComparison.Ordinal));
    }

    [Fact]
    public void ValidAlignFieldsHaveNoErrors()
    {
        Assert.Empty(ValidationErrors("struct: T\nfields:\n  - a: u8\n  - {name: pad, type: {align: 4, from: a, fill: 0xff, check: strict, max: 100}}\n  - {name: p2, type: {align: 8}, if: \"a > 1\"}\n"));
        Assert.Empty(ValidationErrors("struct: T\nparams: {n: u8}\nfields:\n  - {name: pad, type: {align: 4}}\n  - {name: items, type: \"u8[n]\"}\n"));
        Assert.Empty(ValidationErrors("struct: Item\nfields:\n  - more: bool\n  - {name: pad, type: {align: 2}}\n", "struct: T\nfields:\n  - {name: items, type: {array: Item, until: \"!more\"}}\n"));
    }

    [Fact]
    public void AnUntilConditionMayNotUseAnAlignFieldOfTheElement()
    {
        var errors = ValidationErrors("struct: Item\nfields:\n  - {name: pad, type: {align: 2}}\n  - more: bool\n",
            "struct: T\nfields:\n  - {name: items, type: {array: Item, until: \"pad == 0\"}}\n");
        Assert.Contains(errors, e => e.Contains("uses 'pad', which is an align field", StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------ generated code

    public static TheoryData<string> Generators => ["csharp", "csharp-stream", "java-stream"];

    private static FormatProject DiskProject(string tests, params (string File, string Text)[] types)
    {
        var directory = TestPaths.NewTempDirectory();
        ProjectTemplate.Create(directory, "p");
        foreach (var (file, text) in types) File.WriteAllText(Path.Combine(directory, "types", file), text);
        File.WriteAllText(Path.Combine(directory, "tests", "tests.yaml"), tests);
        var project = FormatProject.Load(directory);
        Assert.False(project.Diagnostics.HasErrors, string.Join("\n", project.Diagnostics));
        return project;
    }

    private static readonly (string, string)[] AlignedTypes =
    [
        ("Item.yaml", "struct: Item\nfields:\n  - a: u8\n  - {name: pad, type: {align: 4}}\n  - b: u16\n"),
        ("Shape.yaml", "variant: Shape\ntag: u8\ncases:\n  - {name: none, tag: 0}\n  - {name: item, tag: 1, type: Item}\n"),
        ("Counted.yaml", "struct: Counted\nparams: {n: u8}\nfields:\n  - {name: pad, type: {align: 4}}\n  - {name: x, type: \"u8[n]\"}\n  - {name: pad2, type: {align: 4, from: x}}\n  - y: u8\n"),
        ("Limited.yaml", "struct: Limited\nfields:\n  - a: u16\n  - {name: pad, type: {align: 8, max: 2}}\n  - b: u8\n"),
        ("Aligned.yaml", "struct: Aligned\nfields:\n  - a: u8\n  - {name: pad, type: {align: 4}}\n  - b: u16\n" +
                         "  - {name: pad2, type: {align: 8, from: b, fill: 0xff, check: strict}}\n  - c: u8\n" +
                         "  - {name: pad3, type: {align: 16, fill: 0xdead, check: ignore}}\n  - flag: bool\n" +
                         "  - {name: pad4, type: {align: 8}, if: flag}\n  - d: u8\n  - n: u8\n  - {name: data, type: \"u8[n]\"}\n" +
                         "  - {name: pad5, type: {align: 4, from: data}}\n  - {name: items, type: \"Item[u8]\"}\n  - {name: fixed, type: \"Item[2]\"}\n" +
                         "  - {name: sized, type: {sized: Item, length: u8}}\n  - maybe: Item?\n  - shape: Shape\n" +
                         "  - {name: counted, type: \"Counted(n)\"}\n  - {name: limited, type: Limited}\n  - {name: pad6, type: {align: 32}}\n  - last: u8\n"),
    ];

    [Theory]
    [MemberData(nameof(Generators))]
    public void AlignedStructsMatchTheSimulator(string generator)
    {
        CodegenTests.AssertMatchesSimulator(DiskProject("[]\n", AlignedTypes), generator, 60);
    }

    [Theory]
    [MemberData(nameof(CodegenTests.JavaVariants), MemberType = typeof(CodegenTests))]
    public void AlignedStructsFollowTheJavaOptions(string unsigned, string collections)
    {
        CodegenTests.AssertMatchesSimulator(DiskProject("[]\n", AlignedTypes), "java-stream", 30,
            new JsonObject { ["unsigned"] = unsigned, ["collections"] = collections });
    }

    [Fact]
    public void AlignedStructsWorkInJavaRecords()
    {
        CodegenTests.AssertMatchesSimulator(DiskProject("[]\n", AlignedTypes), "java-stream", 30, new JsonObject { ["records"] = true });
    }

    [Fact]
    public void AlignFieldsHaveNoMembersInTheGeneratedCode()
    {
        var project = DiskProject("[]\n", AlignedTypes);
        foreach (var (generator, options) in new[] { ("csharp", new JsonObject()), ("java-stream", new JsonObject()), ("java-stream", new JsonObject { ["records"] = true }) })
        {
            var target = new CodegenTarget { Name = generator, Generator = generator, Output = "generated", Options = options };
            var output = CodeGeneration.Generate(project, target);
            Assert.False(output.Diagnostics.HasErrors, string.Join("\n", output.Diagnostics));
            var code = output.FileOf("Aligned")!.Content;
            Assert.DoesNotContain("pad", code.Replace("pad2", "").Replace("pad3", ""), StringComparison.Ordinal);
            Assert.Contains("align", code, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>What the generated code does with padding: the simulator and every target must reject or accept the same bytes.</summary>
    [Theory]
    [InlineData("csharp")]
    [InlineData("csharp-stream")]
    [InlineData("java-stream")]
    public void GeneratedCodeChecksTheFillStrictly(string generator)
    {
        var project = DiskProject("""
            - {name: ok, type: Strict, hex: 01 00 00 00 02}
            - {name: written, type: Strict, value: {a: 1, b: 2}, hex: 01 00 00 00 02}
            - {name: foreign, type: Strict, hex: 01 00 07 00 02, expect: {error: "Byte 0x07"}}
            - {name: short, type: Strict, hex: 01 00 00, expect: {error: "Needs 3 bytes"}}
            - {name: pattern, type: Pattern, hex: 01 ff ff ff 02 de ad de 03}
            - {name: limit, type: Limited, hex: 01 00 00 00 00 00 00 00 03}
            - {name: too-much, type: TooMuch, hex: 01 00 00 00 00 00 00 00 03, expect: {error: "content is 4 bytes, but the region can have at most 2"}}
            """,
            ("Strict.yaml", "struct: Strict\nfields:\n  - a: u8\n  - {name: pad, type: {align: 4, check: strict}}\n  - b: u8\n"),
            ("Pattern.yaml", "struct: Pattern\nfields:\n  - a: u8\n  - {name: pad, type: {align: 4, fill: 0xff, check: strict}}\n  - b: u8\n  - {name: pad2, type: {align: 8, fill: 0xdead, check: strict}}\n  - c: u8\n"),
            ("Limited.yaml", "struct: Limited\nfields:\n  - a: u16\n  - {name: pad, type: {align: 8, max: 2}}\n  - b: u8\n"),
            ("TooMuch.yaml", "struct: TooMuch\nfields:\n  - a: u32\n  - {name: pad, type: {align: 8, max: 2}}\n  - b: u8\n"));
        var simulated = TestRunner.Run(project).ToDictionary(r => r.Case.Name);
        foreach (var result in simulated.Values) Assert.True(result.Passed, $"{result.Case.Name}: {result.Summary}");

        var tools = TargetTools.Find();
        if (generator.StartsWith("java", StringComparison.Ordinal) && tools.Java == null) Assert.Skip(JavaToolchain.Missing);
        var results = TargetRunner.Run(project, CodeGeneration.FindTarget(project, generator)!, tools).ToDictionary(r => r.Case.Name);
        foreach (var result in results.Values) Assert.True(result.Passed, $"{result.Case.Name}: {result.Summary}");
    }

    /// <summary>The generated writers must refuse content over the <c>max</c> of an align field; the case runner only feeds bytes to generated code.</summary>
    [Theory]
    [MemberData(nameof(Generators))]
    public void GeneratedWritersCheckTheMaxOfAnAlignField(string generator)
    {
        var project = DiskProject("- {name: too-much, type: TooMuch, value: {a: 1000000, b: 3}, expect: {error: \"content is 4 bytes, but the region can have at most 2\"}}\n",
            ("Limited.yaml", "struct: Limited\nfields:\n  - a: u16\n  - {name: pad, type: {align: 8, max: 2}}\n  - b: u8\n"),
            ("TooMuch.yaml", "struct: TooMuch\nfields:\n  - a: u32\n  - {name: pad, type: {align: 8, max: 2}}\n  - b: u8\n"));
        foreach (var result in TestRunner.Run(project)) Assert.True(result.Passed, $"{result.Case.Name}: {result.Summary}");
        const string tooMuch = "The content is 4 bytes, but the region can have at most 2";
        if (generator == "java-stream")
        {
            var java = JavaToolchain.Find();
            if (java == null) Assert.Skip(JavaToolchain.Missing);
            var target = new CodegenTarget { Name = generator, Generator = generator, Output = "generated", Options = new JsonObject { ["package"] = "generated.test" } };
            var output = CodeGeneration.Generate(project, target);
            Assert.False(output.Diagnostics.HasErrors, string.Join("\n", output.Diagnostics));
            var classes = java.Compile(output, """
                import formatstudio.runtime.*;
                import generated.test.*;

                public final class Harness {
                    static String write(boolean tooMuch) {
                        try {
                            java.io.ByteArrayOutputStream out = new java.io.ByteArrayOutputStream();
                            FormatWriter writer = new FormatWriter(out);
                            if (tooMuch) {
                                TooMuch value = new TooMuch();
                                value.a = 1000000;
                                value.b = 3;
                                value.write(writer);
                            } else {
                                Limited value = new Limited();
                                value.a = 1;
                                value.b = 3;
                                value.write(writer);
                            }
                            return out.size() + " bytes";
                        } catch (Exception e) {
                            return e.getMessage();
                        }
                    }

                    public static void main(String[] args) {
                        System.out.println(write(false));
                        System.out.println(write(true));
                    }
                }
                """, TestPaths.NewTempDirectory());
            Assert.Equal($"9 bytes\n{tooMuch}\n", java.Run(classes, "Harness", ""));
            return;
        }

        var stream = generator == "csharp-stream";
        var csharp = CodeGeneration.Generate(project, new CodegenTarget
        {
            Name = generator, Generator = generator, Output = "generated", Options = new JsonObject { ["namespace"] = "Generated.Test" },
        });
        Assert.False(csharp.Diagnostics.HasErrors, string.Join("\n", csharp.Diagnostics));
        var assembly = GeneratedCodeVerifier.Compile(csharp, stream
            ? """
              using FormatStudio.Runtime;
              public static class Harness {
                public static string Write(bool tooMuch) {
                  try {
                    var buffer = new System.IO.MemoryStream();
                    var writer = new FormatStreamWriter(buffer);
                    if (tooMuch) new global::Generated.Test.TooMuch { a = 1000000, b = 3 }.Write(writer);
                    else new global::Generated.Test.Limited { a = 1, b = 3 }.Write(writer);
                    return buffer.Length + " bytes";
                  } catch (FormatDataException e) { return e.Message; }
                }
              }
              """
            : """
              using FormatStudio.Runtime;
              public static class Harness {
                public static string Write(bool tooMuch) {
                  try {
                    var buffer = new System.Buffers.ArrayBufferWriter<byte>();
                    var writer = new FormatWriter(buffer);
                    if (tooMuch) new global::Generated.Test.TooMuch { a = 1000000, b = 3 }.Write(ref writer);
                    else new global::Generated.Test.Limited { a = 1, b = 3 }.Write(ref writer);
                    return buffer.WrittenCount + " bytes";
                  } catch (FormatDataException e) { return e.Message; }
                }
              }
              """, typeof(FormatStudio.Runtime.FormatReader).Assembly);
        var harness = assembly.GetType("Harness")!;
        Assert.Equal("9 bytes", (string)harness.GetMethod("Write")!.Invoke(null, [false])!);
        Assert.Equal(tooMuch, (string)harness.GetMethod("Write")!.Invoke(null, [true])!);
    }
}
