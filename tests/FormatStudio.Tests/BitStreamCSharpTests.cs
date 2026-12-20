using System.Text.Json.Nodes;
using FormatStudio.Codegen;
using FormatStudio.Codegen.CSharp;
using FormatStudio.Dsl;
using FormatStudio.Model;
using FormatStudio.Projects;
using FormatStudio.Testing;
using FormatStudio.Validation;

namespace FormatStudio.Tests;

/// <summary>
/// The generated C# (<c>csharp</c> over spans and <c>csharp-stream</c> over streams) of the bit-stream fixture project and of small
/// projects of bit constructs: compiled with Roslyn and checked against the simulator, golden vectors through the harness, the
/// types generated for the bit types, weights, constants, ranges, and the names of the runtime types.
/// </summary>
public class BitStreamCSharpTests
{
    private static readonly FormatProject Project = FormatProject.Load(TestPaths.BitStreams);

    public static TheoryData<string> Generators => ["csharp", "csharp-stream"];

    private static IReadOnlyList<CaseResult> Run(FormatProject project, string generator) =>
        TargetRunner.Run(project, BitFuzzTests.TargetOf(generator), TargetTools.Find()).ToList();

    private static string Content(GeneratedOutput output, string name) => output.FileOf(name)!.Content;

    // ------------------------------------------------------------------ the fixture project

    [Theory]
    [MemberData(nameof(Generators))]
    public void GeneratedCSharpMatchesTheSimulator(string generator) =>
        CodegenTests.AssertMatchesSimulator(Project, generator, 40);

    [Theory]
    [MemberData(nameof(Generators))]
    public void TheWholeFixtureProjectGenerates(string generator)
    {
        var output = CodeGeneration.Generate(Project, BitFuzzTests.TargetOf(generator));
        Assert.DoesNotContain(output.Diagnostics, d => d.Severity == Severity.Error);
        var stream = generator == "csharp-stream";
        // Bit definitions read and write bits and are no serializable types; structs and variants with weights get Weight().
        var node = Content(output, "RleNode");
        Assert.Contains(stream ? "public static RleNode Read(FormatStreamBitReader reader, byte width)" : "public static RleNode Read(ref FormatBitReader reader, byte width)", node, StringComparison.Ordinal);
        Assert.Contains(stream ? "public readonly void Write(FormatStreamBitWriter writer, byte width)" : "public readonly void Write(ref FormatBitWriter writer, byte width)", node, StringComparison.Ordinal);
        Assert.DoesNotContain("IFormat", node, StringComparison.Ordinal);
        Assert.Contains("public readonly long Weight()", node, StringComparison.Ordinal);
        Assert.Contains("public readonly long Weight()", Content(output, "LightNode"), StringComparison.Ordinal);
        Assert.Contains("public readonly long Weight()", Content(output, "TextureRun"), StringComparison.Ordinal);
        // The tag of the variant is read as bits, and its cases are the values of that type.
        var light = Content(output, "LightNode");
        Assert.Contains("public enum Case : uint", light, StringComparison.Ordinal);
        Assert.Contains(".ReadBits(2)", light, StringComparison.Ordinal);
        Assert.Contains("writer.WriteBits((ulong)Kind, 2);", light, StringComparison.Ordinal);
        // The region is the only place where bytes meet bits.
        var region = Content(output, "RleRegion");
        Assert.Contains(stream ? "new FormatStreamBitReader(reader)" : "new FormatBitReader(ref reader)", region, StringComparison.Ordinal);
        Assert.Contains(stream ? "new FormatStreamBitWriter(writer)" : "new FormatBitWriter(ref writer)", region, StringComparison.Ordinal);
        Assert.Contains(stream ? ".Finish(180, true, true);" : "reader.Skip(", region, StringComparison.Ordinal);
        Assert.Contains(stream ? ".Finish(180, true);" : "writer.AddWritten(", region, StringComparison.Ordinal);
        // A field called base, conditional fields in the weight and the counts.
        var heightmap = Content(output, "HeightmapNode");
        Assert.Contains("result.@base = ", heightmap, StringComparison.Ordinal);
        Assert.Contains("(long)(this.stepCount ?? default)", heightmap, StringComparison.Ordinal);
        Assert.Contains("reader.CheckCount((long)(result.n ?? default), 0)", heightmap, StringComparison.Ordinal);
        // The runtime is the project's: no files of it are generated.
        Assert.DoesNotContain(output.Files, f => f.Path.Contains("FormatBit", StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Generators))]
    public void TheTypesFollowTheBitFieldConventions(string generator)
    {
        var bits = BitFuzzTests.InMemory(
            "struct: Types\nfields:\n  - {name: flag, type: bit}\n  - {name: small, type: {uint: 5}}\n  - {name: wide, type: {uint: 32}}\n  - {name: wider, type: {uint: 33}}\n" +
            "  - {name: huge, type: {uint: 64}}\n  - {name: signed, type: {int: 17}}\n  - {name: signedWide, type: {int: 33}}\n  - {name: biased, type: {uint: 3, excess: 4}}\n" +
            "  - {name: biasedWide, type: {uint: 40, excess: 5}}\n  - {name: group, type: {bitvar: 3}}\n  - {name: groupWide, type: {bitvar: 7, max: 40}}\n",
            "struct: Dynamic\nparams: {n: u8}\nfields:\n  - {name: u, type: {uint: n}}\n  - {name: s, type: {int: n}}\n  - {name: b, type: {uint: n, excess: 1}}\n",
            "struct: Holder\nfields:\n  - {name: t, type: {bits: Types, fill: 0xb4, always: true}}\n  - {name: n, type: u8, min: 1, max: 40}\n  - {name: d, type: {bits: \"Dynamic(n)\", fill: 0, always: false}}\n");
        var output = CodeGeneration.Generate(bits, BitFuzzTests.TargetOf(generator));
        Assert.DoesNotContain(output.Diagnostics, d => d.Severity == Severity.Error);
        var types = Content(output, "Types");
        foreach (var member in new[]
                 {
                     "public bool flag;", "public uint small;", "public uint wide;", "public ulong wider;", "public ulong huge;", "public int signed;", "public long signedWide;",
                     "public int biased;", "public long biasedWide;", "public uint group;", "public ulong groupWide;",
                 })
            Assert.Contains(member, types, StringComparison.Ordinal);
        var dynamic = Content(output, "Dynamic");
        // A width from an expression can be anything up to 64, so the types are the wide ones.
        foreach (var member in new[] { "public ulong u;", "public long s;", "public long b;" })
            Assert.Contains(member, dynamic, StringComparison.Ordinal);
        CodegenTests.AssertMatchesSimulator(bits, generator, 60);
    }

    // ------------------------------------------------------------------ golden vectors

    /// <summary>The golden vectors (and negative cases) of the fixture's tests, run through the generated C#: bytes in, the same bytes out, or an error.</summary>
    [Theory]
    [MemberData(nameof(Generators))]
    public void GoldenVectorsRunAgainstTheGeneratedCSharp(string generator)
    {
        var results = Run(Project, generator).ToDictionary(r => r.Id);
        var failed = results.Values.Where(r => !r.Passed && !r.Skipped).Select(r => $"{r.Case.Name}: {r.Describe()}").ToList();
        Assert.True(failed.Count == 0, $"{failed.Count} cases fail:\n" + string.Join("\n", failed.Take(10)));
        // Parameterized regions are called with the arguments, the aliases of regions through wrapper structs.
        foreach (var name in new[]
                 {
                     "rle/R5", "rle/R14", "rle/D3-non-canonical", "rle/D5-bytes-after-the-region", "rle/D4-padding-flipped", "rle/overshoot-decode", "rle/width-64", "rle/width-0",
                     "bits/B11-mixed", "bits/uint64", "bits/int64-min", "bits/B8-bitvar3-4096", "heightmap/overshoot-decode", "light/overshoot-decode", "light/L5", "texture/extended-count-with-low-bits",
                     "rle/u32-argument-above-int-max-decode",
                 })
            Assert.True(results[$"{name} [{generator}]"].Passed, $"{name}: {results[$"{name} [{generator}]"].Summary}");
        // A sized region: the length (a varint) counts the padding byte too.
        Assert.True(results[$"rle/sized-length-counts-the-padding [{generator}]"].Passed, results[$"rle/sized-length-counts-the-padding [{generator}]"].Summary);
        Assert.True(results[$"rle/sized-two-bytes [{generator}]"].Passed, results[$"rle/sized-two-bytes [{generator}]"].Summary);
        Assert.True(results.Values.Count(r => r.Passed) >= 75, results.Values.Count(r => r.Passed).ToString());
        // What is skipped: failing to encode (the generated code is only given bytes), and an argument that is no u8.
        Assert.All(results.Values.Where(r => r.Skipped), r =>
            Assert.True(r.Summary.Contains("failing to encode", StringComparison.Ordinal) || r.Summary.Contains("the arguments aren't integers that fit their types", StringComparison.Ordinal), r.Summary));
    }

    [Theory]
    [MemberData(nameof(Generators))]
    public void AnArgumentThatDoesNotFitItsParameterIsLeftToTheSimulator(string generator)
    {
        // The C# harness passes the arguments as literals: 300 is no byte. (The generated Java fails to convert it and so the case fails to decode, too.)
        var project = BitFuzzTests.Folder(
            "- {name: fits, type: \"Narrow(200)\", hex: \"C8\"}\n- {name: toolarge, type: \"Narrow(300)\", hex: \"C8\"}\n- {name: negative, type: \"Narrow(-1)\", hex: \"C8\"}\n",
            ("Narrow.yaml", "struct: Narrow\nparams: {n: u8}\nfields:\n  - {name: a, type: u8, if: \"n > 100\"}\n"));
        var results = Run(project, generator).ToDictionary(r => r.Case.Name);
        Assert.True(results["fits"].Passed, results["fits"].Describe());
        foreach (var name in new[] { "toolarge", "negative" })
            Assert.StartsWith("skipped: Narrow has parameters, and the arguments aren't integers that fit their types", results[name].Summary, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Generators))]
    public void AnUnsigned32ArgumentAboveIntegerMaxValueReachesTheGeneratedCSharpUnchanged(string generator)
    {
        var project = BitFuzzTests.Folder(
            "- {name: big, type: \"Big(4294967295)\", value: {a: 1, b: 2}, hex: \"01 02\"}\n" +
            "- {name: small, type: \"Big(3)\", value: {a: 1}, hex: \"01\"}\n" +
            "- {name: signed, type: \"Signed(-5)\", value: {a: 1, b: 2}, hex: \"01 02\"}\n",
            ("Big.yaml", "struct: Big\nparams: {n: u32}\nfields:\n  - {name: a, type: u8}\n  - {name: b, type: u8, if: \"n > 4000000000\"}\n"),
            ("Signed.yaml", "struct: Signed\nparams: {n: i32}\nfields:\n  - {name: a, type: u8}\n  - {name: b, type: u8, if: \"n < 0\"}\n"));
        foreach (var result in Run(project, generator))
            Assert.True(result.Passed, result.Describe());
    }

    [Theory]
    [MemberData(nameof(Generators))]
    public void RunningCasesAgainstCSharpDoesNotChangeTheProject(string generator)
    {
        // The wrappers of the region aliases are part of a copy, so that a project in use elsewhere never sees them.
        var project = BitFuzzTests.Folder(
            "- {name: ok, type: Region, hex: \"16\", value: {a: 0}}\n",
            ("PW.yaml", "struct: PW\nfields:\n  - {name: a, type: {uint: 3}}\n"),
            ("Region.yaml", "alias: Region\ntype: {bits: PW, fill: 0xb4, always: true}\n"));
        var before = project.Types.Keys.Order(StringComparer.Ordinal).ToList();
        var results = Run(project, generator);
        Assert.True(results.Single().Passed, results.Single().Describe());
        Assert.Equal(before, project.Types.Keys.Order(StringComparer.Ordinal).ToList());
    }

    [Theory]
    [MemberData(nameof(Generators))]
    public void ADefinitionNamedLikeAWrapperIsNeitherReplacedNorRemoved(string generator)
    {
        var project = BitFuzzTests.Folder(
            "- {name: ok, type: Region, hex: \"16\"}\n",
            ("PW.yaml", "struct: PW\nfields:\n  - {name: a, type: {uint: 3}}\n"),
            ("Region.yaml", "alias: Region\ntype: {bits: PW, fill: 0xb4, always: true}\n"),
            ("FsRegion_Region.yaml", "struct: FsRegion_Region\nfields:\n  - {name: mine, type: u8}\n"));
        var mine = project.Find("FsRegion_Region");
        var exception = Assert.Throws<GeneratedCodeException>(() => { Run(project, generator); });
        Assert.Contains("FsRegion_Region", exception.Message, StringComparison.Ordinal);
        Assert.Same(mine, project.Find("FsRegion_Region"));
    }

    // ------------------------------------------------------------------ values, ranges, constants

    [Theory]
    [MemberData(nameof(Generators))]
    public void WideBitIntegersMatchTheSimulator(string generator)
    {
        var project = BitFuzzTests.InMemory(
            "struct: Wide\nfields:\n  - {name: a, type: {uint: 40}}\n  - {name: b, type: {bitvar: 7, max: 40}}\n  - {name: c, type: {int: 33}}\n  - {name: d, type: {uint: 31}}\n" +
            "  - {name: e, type: {uint: 3, excess: 4}}\n  - {name: f, type: bit}\n  - {name: g, type: {uint: 64}}\n  - {name: h, type: {bitvar: 7, max: 64}}\n  - {name: i, type: {int: 64}}\n  - {name: j, type: {uint: 0}}\n",
            "struct: Holder\nfields:\n  - {name: w, type: {bits: Wide, fill: 0xb4, always: true}}\n");
        CodegenTests.AssertMatchesSimulator(project, generator, 60);
    }

    [Theory]
    [MemberData(nameof(Generators))]
    public void ArraysWithATotalOfBitsMatchTheSimulator(string generator)
    {
        // The elements of a total that are no structs: a bit weighs 1, like an integer or a group.
        var project = BitFuzzTests.InMemory(
            "struct: Bits\nfields:\n  - {name: items, type: {array: bit, total: 7}}\n  - {name: numbers, type: {array: {uint: 3}, total: 5}}\n  - {name: counts, type: {array: {bitvar: 2}, total: 3}}\n" +
            "  - {name: signed, type: {array: {int: 4}, total: 2}}\n  - {name: none, type: {array: bit, total: 0}}\n",
            "struct: Holder\nfields:\n  - {name: r, type: {bits: Bits, fill: 0xb4, always: true}}\n");
        CodegenTests.AssertMatchesSimulator(project, generator, 40);
    }

    [Theory]
    [MemberData(nameof(Generators))]
    public void GeneratedCSharpChecksRangesOfBitIntegers(string generator)
    {
        var project = BitFuzzTests.InMemory(
            "struct: Small\nfields:\n  - {name: a, type: {uint: 5}, min: 2, max: 20}\n  - {name: b, type: {bitvar: 3}, max: 9}\n  - {name: c, type: {int: 5}, min: -3}\n  - {name: d, type: {uint: 3, excess: 4}, max: 1}\n  - {name: e, type: {uint: 64}, max: 10}\n",
            "struct: Holder\nfields:\n  - {name: s, type: {bits: Small, fill: 0xb4, always: true}}\n");
        var options = new JsonObject { ["validateRanges"] = true };
        var output = CodeGeneration.Generate(project, BitFuzzTests.TargetOf(generator, options));
        Assert.DoesNotContain(output.Diagnostics, d => d.Severity == Severity.Error);
        var small = Content(output, "Small");
        foreach (var name in new[] { "a", "b", "c", "d", "e" })
            Assert.Contains($"Small.{name} is out of range", small, StringComparison.Ordinal);
        CodegenTests.AssertMatchesSimulator(project, generator, 40, options);
        // Without validateRanges nothing is checked.
        Assert.DoesNotContain("is out of range", Content(CodeGeneration.Generate(project, BitFuzzTests.TargetOf(generator)), "Small"), StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Generators))]
    public void ConstantsOfBitTypesAreGeneratedAndChecked(string generator)
    {
        var project = BitFuzzTests.Folder(
            "- {name: constants, type: Holder, value: {r: {x: 9}}, hex: \"BE A5 90\"}\n" +
            "- {name: wrong-constant, type: Holder, hex: \"3E A5 90\", expect: {fails: decode}}\n",
            ("C.yaml", "struct: C\nfields:\n  - {name: magic, type: {uint: 3}, const: 5}\n  - {name: flag, type: bit, const: true}\n" +
                       "  - {name: signed, type: {int: 5}, const: -3}\n  - {name: biased, type: {uint: 3, excess: 4}, const: -2}\n" +
                       "  - {name: group, type: {bitvar: 3}, const: 5}\n  - {name: x, type: {uint: 4}}\n"),
            ("Holder.yaml", "struct: Holder\nfields:\n  - {name: r, type: {bits: C, fill: 0, always: true}}\n"));
        var output = CodeGeneration.Generate(project, BitFuzzTests.TargetOf(generator));
        Assert.DoesNotContain(output.Diagnostics, d => d.Severity == Severity.Error);
        var code = Content(output, "C");
        Assert.Contains("if (__magic != (uint)5) throw new FormatDataException(\"C.magic must be (uint)5\");", code, StringComparison.Ordinal);
        Assert.Contains("if (__flag != true)", code, StringComparison.Ordinal);
        Assert.Contains("if (__signed != (int)-3)", code, StringComparison.Ordinal);
        Assert.Contains("if (__biased != (int)-2)", code, StringComparison.Ordinal);
        CodegenTests.AssertMatchesSimulator(project, generator, 20);
        foreach (var result in Run(project, generator).Where(r => !r.Skipped))
            Assert.True(result.Passed, result.Describe());
    }

    // ------------------------------------------------------------------ weights

    [Theory]
    [MemberData(nameof(Generators))]
    public void AMemberCalledWeightIsRenamedOnlyInTypesWithAWeightMethod(string generator)
    {
        var project = BitFuzzTests.InMemory(
            "struct: Item\nfields:\n  - {name: Weight, type: f32}\n  - {name: name, type: u8}\n",
            "struct: Heavy\nweight: \"Weight + 1\"\nfields:\n  - {name: Weight, type: {uint: 2}}\n",
            "variant: Choice\ntag: {uint: 1}\ncases:\n  - {name: Weight, tag: 0, type: {uint: 2}, weight: 1}\n  - {name: other, tag: 1, weight: 2}\n",
            "struct: Holder\nfields:\n  - {name: r, type: {bits: {array: Heavy, total: 6}, fill: 0xb4, always: true}}\n  - {name: c, type: {bits: {array: Choice, total: 4}, fill: 0xb4, always: true}}\n");
        var output = CodeGeneration.Generate(project, BitFuzzTests.TargetOf(generator));
        Assert.DoesNotContain(output.Diagnostics, d => d.Severity == Severity.Error);
        // Without a weight method nothing clashes, so the member keeps its name.
        Assert.Contains("public float Weight;", Content(output, "Item"), StringComparison.Ordinal);
        var heavy = Content(output, "Heavy");
        Assert.Contains("public uint WeightValue;", heavy, StringComparison.Ordinal);
        Assert.Contains("public readonly long Weight()", heavy, StringComparison.Ordinal);
        Assert.Contains("this.WeightValue", heavy, StringComparison.Ordinal);
        var choice = Content(output, "Choice");
        Assert.Contains("public uint WeightValue;", choice, StringComparison.Ordinal);
        Assert.Contains("public readonly long Weight()", choice, StringComparison.Ordinal);
        CodegenTests.AssertMatchesSimulator(project, generator, 30);
    }

    [Theory]
    [MemberData(nameof(Generators))]
    public void ANegativeWeightIsADataErrorInTheGeneratedCSharpLikeInTheSimulator(string generator)
    {
        var project = BitFuzzTests.Folder(
            "- {name: negative, type: Negatives, hex: \"16 00\", expect: {error: \"which is not a non-negative integer\", fails: decode}}\n" +
            "- {name: huge, type: Huges, hex: \"76\", expect: {error: \"which is not a non-negative integer\", fails: decode}}\n" +
            "- {name: fine, type: Fine, value: {r: [{a: 2}, {a: 1}]}, hex: \"9B\"}\n",
            ("NW.yaml", "struct: NW\nweight: \"a - 2\"\nfields:\n  - {name: a, type: {uint: 3}}\n"),
            ("Negatives.yaml", "alias: Negatives\ntype: {bits: {array: NW, total: 3}}\n"),
            // 3 * 1000000000 is above int.MaxValue: it would reach the total exactly if the weight were not checked.
            ("HW.yaml", "struct: HW\nweight: \"a * 1000000000\"\nfields:\n  - {name: a, type: {uint: 3}}\n"),
            ("Huges.yaml", "alias: Huges\ntype: {bits: {array: HW, total: 3000000000}}\n"),
            ("PW.yaml", "struct: PW\nweight: \"a + 1\"\nfields:\n  - {name: a, type: {uint: 2}}\n"),
            ("Fine.yaml", "struct: Fine\nfields:\n  - {name: r, type: {bits: {array: PW, total: 5}, fill: 0xb4, always: true}}\n"));
        var generated = CodeGeneration.Generate(project, BitFuzzTests.TargetOf(generator));
        Assert.DoesNotContain(generated.Diagnostics, d => d.Severity == Severity.Error);
        // Both loops (the reader and the writer of an array with a total) check every weight.
        var fine = Content(generated, "Fine");
        Assert.Equal(2, fine.Split("which is not a non-negative integer", StringSplitOptions.None).Length - 1);
        Assert.Contains("> int.MaxValue", fine, StringComparison.Ordinal);
        var results = Run(project, generator).ToDictionary(r => r.Case.Name);
        foreach (var name in new[] { "negative", "huge", "fine" })
            Assert.True(results[name].Passed, results[name].Describe());
        // The simulator agrees: both halves of the range are data errors there.
        var simulated = TestRunner.Run(project).ToDictionary(r => r.Case.Name);
        Assert.True(simulated["negative"].Passed, simulated["negative"].Describe());
        Assert.True(simulated["huge"].Passed, simulated["huge"].Describe());
    }

    [Theory]
    [MemberData(nameof(Generators))]
    public void ACaseWithoutAWeightThrowsADataError(string generator)
    {
        // The validator doesn't let such a variant be an element of an array with a total, so Weight() is never called by generated code;
        // if it is, it is a data error like in the simulator.
        var project = BitFuzzTests.InMemory(
            "variant: Half\ntag: {uint: 1}\ncases:\n  - {name: a, tag: 0, type: {uint: 2}, weight: 1}\n  - {name: b, tag: 1}\n",
            "variant: Whole\ntag: {uint: 1}\ncases:\n  - {name: a, tag: 0, type: {uint: 2}, weight: value}\n  - {name: b, tag: 1, weight: 2}\n",
            "struct: Holder\nfields:\n  - {name: h, type: {bits: Half, fill: 0xb4, always: true}}\n  - {name: w, type: {bits: Whole, fill: 0xb4, always: true}}\n");
        var output = CodeGeneration.Generate(project, BitFuzzTests.TargetOf(generator));
        Assert.DoesNotContain(output.Diagnostics, d => d.Severity == Severity.Error);
        var half = Content(output, "Half");
        Assert.Contains("throw new FormatDataException(\"Case b of Half has no weight; add 'weight:' to it\");", half, StringComparison.Ordinal);
        Assert.Contains("return 1L;", half, StringComparison.Ordinal);
        Assert.DoesNotContain("NotSupported", half, StringComparison.Ordinal);
        // A case that weighs its (integer) value.
        Assert.Contains("(long)a", Content(output, "Whole"), StringComparison.Ordinal);
        CodegenTests.AssertMatchesSimulator(project, generator, 20);
    }

    [Theory]
    [MemberData(nameof(Generators))]
    public void ConditionalFieldsAndVirtualFieldsInWeightsAndLengthsMatchTheSimulator(string generator)
    {
        var project = BitFuzzTests.InMemory(
            "struct: Node\nweight: \"extra + n\"\nfields:\n  - {name: kind, type: {uint: 1}}\n  - {name: n, type: {uint: 2}}\n  - {name: more, type: {uint: 2}, if: \"kind == 1\"}\n" +
            "  - {name: extra, type: {uint: 8}, computed: \"more + 1\", virtual: true}\n  - {name: list, type: {array: {uint: 2}, length: extra}}\n",
            "struct: Holder\nfields:\n  - {name: r, type: {bits: {array: Node, total: 9}, fill: 0xb4, always: true}}\n");
        CodegenTests.AssertMatchesSimulator(project, generator, 40);
    }

    // ------------------------------------------------------------------ the runtime's names and other generators

    [Fact]
    public void TheBitReaderAndWriterTypesAreOptions()
    {
        var options = CSharpOptions.From(new JsonObject(), CSharpIo.Span);
        Assert.Equal("FormatBitReader", options.BitReaderType);
        Assert.Equal("FormatBitWriter", options.BitWriterType);
        var stream = CSharpOptions.From(new JsonObject(), CSharpIo.Stream);
        Assert.Equal("FormatStreamBitReader", stream.BitReaderType);
        Assert.Equal("FormatStreamBitWriter", stream.BitWriterType);
        foreach (var generator in new[] { "csharp", "csharp-stream" })
        {
            var output = CodeGeneration.Generate(Project, BitFuzzTests.TargetOf(generator, new JsonObject { ["bitReader"] = "MyBitReader", ["bitWriter"] = "MyBitWriter" }));
            var region = Content(output, "RleRegion");
            Assert.Contains("new MyBitReader(", region, StringComparison.Ordinal);
            Assert.Contains("new MyBitWriter(", region, StringComparison.Ordinal);
            Assert.Contains(generator == "csharp" ? "Read(ref MyBitReader reader, byte width)" : "Read(MyBitReader reader, byte width)", Content(output, "RleNode"), StringComparison.Ordinal);
            Assert.DoesNotContain("FormatBitReader", region, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void TheDefaultAndStreamGeneratorsGenerateTheSameDefinitions()
    {
        var span = CodeGeneration.Generate(Project, BitFuzzTests.TargetOf("csharp"));
        var stream = CodeGeneration.Generate(Project, BitFuzzTests.TargetOf("csharp-stream"));
        Assert.Equal(span.Files.Select(f => f.Path).Order().ToList(), stream.Files.Select(f => f.Path).Order().ToList());
    }

    [Fact]
    public void ProjectsWithoutBitConstructsGenerateTheSame()
    {
        // The KitchenSink project has no bits: what C# generates doesn't change with the bit support.
        foreach (var generator in new[] { "csharp", "csharp-stream" })
        {
            var output = CodeGeneration.Generate(CodegenTests.KitchenSink(), BitFuzzTests.TargetOf(generator));
            Assert.DoesNotContain(output.Diagnostics, d => d.Severity == Severity.Error);
            Assert.DoesNotContain(output.Files, f => f.Content.Contains("Bit", StringComparison.Ordinal) && f.Content.Contains("FormatBit", StringComparison.Ordinal));
        }
    }
}
