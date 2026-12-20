using System.Text.Json.Nodes;
using FormatStudio.Codegen;
using FormatStudio.Dsl;
using FormatStudio.Model;
using FormatStudio.Projects;
using FormatStudio.Simulation;
using FormatStudio.Testing;
using FormatStudio.Validation;

namespace FormatStudio.Tests;

/// <summary>
/// The simulator, validator and test runner with bit regions on the fixture project <c>tests/bit-streams</c>: the golden vectors
/// (checked against an independent model of the Kotlin writers), the failures a stream can end in, spans with bit offsets,
/// weights, virtual fields, fuzzing of the four formats, and the bit-domain exclusions.
/// </summary>
public class BitStreamSuiteTests
{
    private static readonly ProjectSuite Suite = ProjectSuite.Get(TestPaths.BitStreams);

    public static IEnumerable<object[]> Cases => Suite.Cases();

    /// <summary>Every case of tests/bit-streams (golden vectors and negative cases) as a test of its own.</summary>
    [Theory]
    [MemberData(nameof(Cases))]
    public void Case(string id)
    {
        var result = Suite.Run(id);
        Assert.False(result.Skipped, result.Summary);
        Assert.True(result.Passed, result.Describe());
    }

    [Fact]
    public void TheFixtureProjectHasNoErrorsAndNoCodegenTargets()
    {
        Assert.DoesNotContain(Suite.Project.Diagnostics, d => d.Severity == Severity.Error);
        Assert.Empty(Suite.Project.Settings.Codegen);
        Assert.True(Suite.Project.Tests.Count >= 95, Suite.Project.Tests.Count.ToString());
    }
}

public class BitStreamTests
{
    private static readonly FormatProject Project = FormatProject.Load(TestPaths.BitStreams);
    private static readonly Codec Codec = new(Project);

    private static byte[] Hex(string text) => FormatStudio.Simulation.Hex.Parse(text);

    private static DecodeResult Decode(string type, string hex) => Codec.Decode(type, Hex(hex));

    private static IEnumerable<string> Messages(DiagnosticBag diagnostics, Severity severity) =>
        diagnostics.Where(d => d.Severity == severity).Select(d => d.Message);

    // ------------------------------------------------------------------ strict and lenient padding

    [Fact]
    public void PaddingThatIsNotThePatternIsAnErrorWhenStrictAndAWarningWhenWarn()
    {
        // R2 = 96: 10 1 | 10 0 | 1 -> the padding bits are 10110 ... flip the last one.
        var strict = Decode("RleRegion(2, 1)", "97");
        Assert.Contains(Messages(strict.Diagnostics, Severity.Error), m => m.Contains("Invalid padding at bit", StringComparison.Ordinal));

        var warn = Decode("RleWarnRegion(2, 1)", "97");
        Assert.True(warn.Success, string.Join("\n", warn.Diagnostics));
        Assert.Contains(Messages(warn.Diagnostics, Severity.Warning), m => m.Contains("Invalid padding at bit", StringComparison.Ordinal));
        Assert.Equal(1, warn.Consumed);

        // The right padding gives neither.
        var good = Decode("RleWarnRegion(2, 1)", "96");
        Assert.Empty(good.Diagnostics);
    }

    [Fact]
    public void ABitvarWithMoreGroupsThanNeededIsAcceptedWithAWarning()
    {
        // bitvar(3) groups come low first: 1 101 | 0 000 is 5 with a useless last group of zeros (the minimal form is 0 101).
        // The 8 bits are aligned, so the full padding byte follows.
        var bytes = Hex("D0 B4");
        var result = Codec.Decode("PadVar3", bytes);
        Assert.Contains(Messages(result.Diagnostics, Severity.Warning), m => m.Contains("zero group", StringComparison.Ordinal));
        Assert.Equal(5L, (long)result.Value!);
        // The writer always gives the minimal form, so the bytes of the round trip differ.
        Assert.NotEqual(bytes, Codec.Encode("PadVar3", result.Value).Bytes);
    }

    [Fact]
    public void AnAlignedRegionEndsWithAFullPaddingByte()
    {
        Assert.Equal(Hex("FF B4"), Codec.Encode("PadByte", JsonValue.Create(255)).Bytes);
        var shortData = Decode("PadByte", "FF");
        Assert.Contains(Messages(shortData.Diagnostics, Severity.Error), m => m.Contains("Needs", StringComparison.Ordinal) || m.Contains("remaining", StringComparison.OrdinalIgnoreCase));
    }

    // ------------------------------------------------------------------ spans

    [Fact]
    public void SpansHaveBitOffsetsInTheRegionAndWholeBytesOutside()
    {
        // R5: 16 cells of width 3 in 7 bytes.
        var result = Decode("RleRegion(16, 3)", "50 0C 53 80 E2 54 DD");
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        var all = result.Root.Descendants().ToList();
        Assert.Null(result.Root.BitOffset);
        Assert.Equal(7, result.Root.Length);

        var content = all.Single(n => n.Name == "content");
        Assert.Equal(0L, content.BitOffset);
        Assert.Equal(53, content.BitLength);

        var padding = all.Single(n => n.Name == "padding");
        Assert.Equal(53L, padding.BitOffset);
        Assert.Equal(3, padding.BitLength);
        Assert.Equal(6, padding.Offset);
        Assert.Equal(1, padding.Length);

        // The nodes of the stream are consecutive and don't overlap.
        var nodes = all.Single(n => n.Name == "nodes").Children;
        long position = 0;
        foreach (var node in nodes)
        {
            Assert.Equal(position, node.BitOffset);
            position += node.BitLength!.Value;
            Assert.Equal((int)(node.BitOffset!.Value / 8), node.Offset);
            Assert.Equal((int)((node.BitOffset.Value + node.BitLength.Value + 7) / 8) - node.Offset, node.Length);
        }

        Assert.Equal(53, position);
    }

    [Fact]
    public void AtBitFindsTheFieldOfABit()
    {
        var result = Decode("RleRegion(16, 3)", "50 0C 53 80 E2 54 DD");
        // Bits 0-1 are the marker of the first node, bits 2-5 its count (bitvar: 1 + 3 bits), the rest the index.
        Assert.Equal("runs.nodes[0].marker", result.Root.AtBit(0)!.Path);
        Assert.Equal("runs.nodes[0].count", result.Root.AtBit(3)!.Path);
        Assert.Equal("runs.nodes[0].index", result.Root.AtBit(6)!.Path);
        Assert.Equal("runs.padding", result.Root.AtBit(55)!.Path);
        Assert.Null(result.Root.AtBit(56));
    }

    [Fact]
    public void TheCoveringBytesOfAFieldIncludePartialBytes()
    {
        var result = Decode("RleRegion(2, 1)", "96");
        var node = result.Root.Descendants().First(n => n.Name == "marker");
        Assert.Equal(0, node.Offset);
        Assert.Equal(1, node.Length);
        Assert.Equal(2, node.BitLength);
    }

    // ------------------------------------------------------------------ test runner: field of a difference

    [Fact]
    public void ATestCaseNamesTheFieldOfTheFirstDifferentBit()
    {
        var directory = TestPaths.NewTempDirectory();
        Directory.CreateDirectory(Path.Combine(directory, "types"));
        Directory.CreateDirectory(Path.Combine(directory, "tests"));
        File.WriteAllText(Path.Combine(directory, "bits.fstudio.yaml"), "name: t\nsources:\n  - types/**/*.yaml\ntests:\n  - tests/**/*.yaml\n");
        File.WriteAllText(Path.Combine(directory, "types", "RleNode.yaml"), File.ReadAllText(Path.Combine(TestPaths.BitStreams, "types", "RleNode.yaml")));
        File.WriteAllText(Path.Combine(directory, "types", "RleRuns.yaml"), File.ReadAllText(Path.Combine(TestPaths.BitStreams, "types", "RleRuns.yaml")));
        File.WriteAllText(Path.Combine(directory, "types", "Wrapper.yaml"),
            "struct: Wrapper\nfields:\n  - {name: runs, type: {bits: \"RleRuns(2, 1)\", fill: 0xb4, always: true, check: warn}}\n");
        // 96 = single 0, single 1. The value encodes to 96 = 100 101 10; 90 = 100 100 00 differs first in bit 5, the index of the second node.
        File.WriteAllText(Path.Combine(directory, "tests", "t.yaml"),
            "- {name: differs, type: Wrapper, value: {runs: {nodes: [{marker: 2, index: 0}, {marker: 2, index: 1}]}}, hex: \"90\"}\n");
        var project = FormatProject.Load(directory);
        Assert.DoesNotContain(project.Diagnostics, d => d.Severity == Severity.Error);
        var result = TestRunner.Run(project).Single();
        Assert.False(result.Passed);
        var failure = result.Failures.First(f => f.Kind == CaseFailureKind.Mismatch);
        Assert.Equal("runs.nodes[1].index", failure.Path);
    }

    // ------------------------------------------------------------------ weights

    [Fact]
    public void WeightsOfStructsVariantCasesAndBits()
    {
        var context = new ValueContext(Project, false);
        long Weight(string type, string json) => context.Weight(Project.Normalize(Codec.ParseType(type)), JsonNode.Parse(json), null);

        Assert.Equal(5, Weight("RleNode(3)", "{\"marker\": 1, \"count\": 5, \"index\": 0}"));
        Assert.Equal(1, Weight("RleNode(3)", "{\"marker\": 2, \"index\": 0}"));
        Assert.Equal(2, Weight("RleNode(3)", "{\"marker\": 3, \"index\": 0}"));
        Assert.Equal(4, Weight("LightNode", "{\"increasing\": {\"value\": 1, \"count\": 4}}"));
        Assert.Equal(1, Weight("bit", "true"));
    }
}

/// <summary>The validator's rules for bit regions, and what is left out of fuzzing and the generated code's checks.</summary>
public class BitValidationTests
{
    private static List<string> Messages(Severity severity, params string[] definitions)
    {
        var parsed = definitions.Select(yaml => Dsl.DslReader.Read(yaml, "test.yaml", []) ?? throw new InvalidOperationException(yaml));
        var project = FormatProject.InMemory(parsed);
        Validator.Validate(project);
        return project.Diagnostics.Where(d => d.Severity == severity).Select(d => d.Message).ToList();
    }

    /// <summary>The errors of the DSL reader, for what is already rejected when a definition is read.</summary>
    private static List<string> ReadErrors(string yaml)
    {
        var diagnostics = new DiagnosticBag();
        Assert.Null(DslReader.Read(yaml, "test.yaml", diagnostics));
        return diagnostics.Where(d => d.Severity == Severity.Error).Select(d => d.Message).ToList();
    }

    private const string Node = "struct: N\nweight: 1\nfields:\n  - {name: a, type: {uint: 2}}\n";

    [Fact]
    public void AStructIsEitherBitOrByte()
    {
        var errors = Messages(Severity.Error, "struct: S\nfields:\n  - {name: a, type: {uint: 3}}\n  - {name: b, type: u8}\n");
        Assert.Contains(errors, e => e == "Field 'a' is a bit type but 'b' is a byte type; a struct is either bit or byte");
        Assert.Empty(Messages(Severity.Error, "struct: S\nfields:\n  - {name: a, type: {uint: 3}}\n  - {name: b, type: bit}\n"));
    }

    [Fact]
    public void AVariantIsEitherBitOrByte()
    {
        var errors = Messages(Severity.Error,
            "variant: V\ntag: {uint: 1}\ncases:\n  - {name: a, tag: 0, type: {uint: 2}, weight: 1}\n  - {name: b, tag: 1, type: u8, weight: 1}\n");
        Assert.Contains(errors, e => e.StartsWith("Variant V:", StringComparison.Ordinal) && e.Contains("a variant is either bit or byte", StringComparison.Ordinal));
    }

    [Fact]
    public void RegionsDoNotNest()
    {
        var errors = Messages(Severity.Error, "struct: Inner\nfields:\n  - {name: r, type: {bits: bit}}\n",
            "struct: Outer\nfields:\n  - {name: r, type: {bits: Inner}}\n");
        Assert.Contains(errors, e => e == "A bit region can't contain another bit region");
    }

    [Fact]
    public void ARegionInARegionIsReportedOnce()
    {
        var errors = Messages(Severity.Error, "struct: S\nfields:\n  - {name: r, type: {bits: {bits: {uint: 3}}}}\n");
        Assert.Equal(["A bit region can't contain another bit region"], errors);
    }

    [Fact]
    public void SizeofAndCrc32CountWholeBytesOnly()
    {
        var bits = "struct: S\nfields:\n  - {name: a, type: {uint: 3}}\n  - {name: s, type: {uint: 4}, computed: \"sizeof(a)\"}\n";
        Assert.Contains("sizeof() counts whole bytes, but 'a' is made of bits", Messages(Severity.Error, bits));
        var crc = "struct: S\nfields:\n  - {name: a, type: {uint: 3}}\n  - {name: s, type: u32, computed: \"crc32(a)\", verify: strict}\n";
        Assert.Contains("crc32() counts whole bytes, but 'a' is made of bits", Messages(Severity.Error, crc));
        // In bytes, and in a struct next to a region, they are fine.
        Assert.Empty(Messages(Severity.Error,
            "struct: S\nfields:\n  - {name: a, type: u8}\n  - {name: s, type: u8, computed: \"sizeof(a)\"}\n  - {name: c, type: u32, computed: \"crc32(a)\"}\n"));
        Assert.Empty(Messages(Severity.Error,
            "struct: S\nfields:\n  - {name: r, type: {bits: {uint: 8}}}\n  - {name: s, type: u8, computed: \"sizeof(r)\"}\n"));
    }

    [Fact]
    public void BitTypesOutsideARegionAreRejected()
    {
        // A bit type is fine in a struct that is used in a region only; as a field of a byte struct it is a mixed struct.
        var errors = Messages(Severity.Error, "struct: S\nfields:\n  - {name: a, type: u8}\n  - {name: b, type: bit}\n");
        Assert.Contains(errors, e => e.Contains("a struct is either bit or byte", StringComparison.Ordinal));
        errors = Messages(Severity.Error, "packet: P\nid: 1\nfields:\n  - {name: a, type: bit}\n");
        Assert.Contains(errors, e => e.Contains("is made of bits", StringComparison.Ordinal));
    }

    [Fact]
    public void ByteTypesInARegionAreRejected()
    {
        var errors = Messages(Severity.Error, "struct: S\nfields:\n  - {name: r, type: {bits: u8}}\n");
        Assert.Contains(errors, e => e.Contains("can't be used in a bit region; use uint, bit or bitvar", StringComparison.Ordinal));
        errors = Messages(Severity.Error, "struct: S\nfields:\n  - {name: r, type: {bits: {array: bit}}}\n");
        Assert.Contains(errors, e => e.Contains("arrays in a bit region need a fixed count, a length expression or total", StringComparison.Ordinal));
    }

    [Fact]
    public void ADefinitionOfBitsCannotBeUsedFromBothDomains()
    {
        var errors = Messages(Severity.Error, Node,
            "struct: Bytes\nfields:\n  - {name: n, type: N}\n  - {name: x, type: u8}\n");
        Assert.NotEmpty(errors);
        errors = Messages(Severity.Error, Node,
            "struct: Both\nfields:\n  - {name: r, type: {bits: N}}\n  - {name: n, type: N}\n");
        Assert.Contains(errors, e => e.Contains("has nothing on the wire of its own, but is used in bits", StringComparison.Ordinal) || e.Contains("bit", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("{uint: 65}", "uint 65 is not in")]
    [InlineData("{int: 0}", "int 0 is not in")]
    [InlineData("{uint: 3, excess: 4, }", null)]
    public void WidthsAreChecked(string type, string? message)
    {
        var errors = Messages(Severity.Error, $"struct: S\nfields:\n  - {{name: r, type: {{bits: {type}}}}}\n");
        if (message != null) Assert.Contains(errors, e => e.Contains(message, StringComparison.Ordinal));
        else Assert.DoesNotContain(errors, e => e.Contains("width", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void SignedIntegersTakeNoExcess()
    {
        Assert.Contains(ReadErrors("struct: S\nfields:\n  - {name: r, type: {bits: {int: 4, excess: 2}}}\n"), e => e.Contains("'excess' needs 'uint'", StringComparison.Ordinal));
    }

    [Fact]
    public void BitvarGroupAndMaxAreChecked()
    {
        Assert.Contains(Messages(Severity.Error, "struct: S\nfields:\n  - {name: r, type: {bits: {bitvar: 8}}}\n"), e => e.Contains("is not in 1 to 7 bits per group", StringComparison.Ordinal));
        Assert.Contains(Messages(Severity.Error, "struct: S\nfields:\n  - {name: r, type: {bits: {bitvar: 3, max: 65}}}\n"), e => e.Contains("which is not in 1 to 64", StringComparison.Ordinal));
    }

    [Fact]
    public void TotalNeedsElementsWithAWeight()
    {
        var errors = Messages(Severity.Error, "struct: E\nfields:\n  - {name: a, type: {uint: 2}}\n",
            "struct: S\nfields:\n  - {name: r, type: {bits: {array: E, total: 4}}}\n");
        Assert.Contains(errors, e => e == "Element type E has no weight; add 'weight:' to E or its cases");
        errors = Messages(Severity.Error, "struct: S\nfields:\n  - {name: a, type: {array: u8, total: 4}}\n");
        Assert.Contains(errors, e => e.Contains("'total' needs struct, variant or bit elements", StringComparison.Ordinal));
        errors = Messages(Severity.Error, "variant: V\ntag: {uint: 1}\ncases:\n  - {name: a, tag: 0, type: {uint: 2}, weight: 1}\n  - {name: b, tag: 1}\n",
            "struct: S\nfields:\n  - {name: r, type: {bits: {array: V, total: 4}}}\n");
        Assert.Contains(errors, e => e.Contains("Element type V has no weight", StringComparison.Ordinal) && e.Contains("(b)", StringComparison.Ordinal));
        Assert.Empty(Messages(Severity.Error, Node, "struct: S\nfields:\n  - {name: r, type: {bits: {array: N, total: 4}}}\n"));
    }

    [Fact]
    public void ANegativeTotalIsAnError()
    {
        var errors = Messages(Severity.Error, Node, "struct: S\nfields:\n  - {name: r, type: {bits: {array: N, total: -1}}}\n");
        Assert.Contains(errors, e => e.Contains("total of an array can't be negative", StringComparison.Ordinal));
    }

    [Fact]
    public void AWeightThatIsAlwaysZeroIsAWarning()
    {
        var warnings = Messages(Severity.Warning, "struct: Z\nweight: 0\nfields:\n  - {name: a, type: {uint: 2}}\n",
            "struct: S\nfields:\n  - {name: r, type: {bits: {array: Z, total: 4}}}\n");
        Assert.Contains(warnings, w => w.Contains("weight is always 0; the list can't terminate", StringComparison.Ordinal));
    }

    [Fact]
    public void AWeightCannotUseParameters()
    {
        var errors = Messages(Severity.Error, "struct: P\nparams: {w: u8}\nweight: w\nfields:\n  - {name: a, type: {uint: 2}}\n");
        Assert.Contains(errors, e => e.Contains("which is a parameter; a weight can only use the fields of the element", StringComparison.Ordinal));
    }

    [Fact]
    public void ABitTagMustFitItsWidthAndUnnamedTagsAreReported()
    {
        var errors = Messages(Severity.Error, "variant: V\ntag: {uint: 1}\ncases:\n  - {name: a, tag: 0}\n  - {name: b, tag: 2}\n");
        Assert.Contains(errors, e => e.Contains("Tag 2 of case b doesn't fit uint 1", StringComparison.Ordinal));
        Assert.Contains(ReadErrors("variant: V\ntag: {uint: 2, excess: 1}\ncases:\n  - {name: a, tag: 0}\n"), e => e.Contains("A bit tag must be {uint: n}", StringComparison.Ordinal));
        var infos = Messages(Severity.Info, "variant: V\ntag: {uint: 2}\ncases:\n  - {name: a, tag: 0}\n  - {name: b, tag: 1}\n");
        Assert.Contains(infos, i => i.Contains("tags 2 and 3 are not cases; decoding", StringComparison.Ordinal));
    }

    [Fact]
    public void AVirtualFieldNeedsAnExpression()
    {
        Assert.Contains(ReadErrors("struct: S\nfields:\n  - {name: a, type: u8, virtual: true}\n"), e => e.Contains("'virtual' needs a 'computed' field", StringComparison.Ordinal));
        Assert.Empty(Messages(Severity.Error, "struct: S\nfields:\n  - {name: a, type: u8}\n  - {name: b, type: u8, computed: a, virtual: true}\n"));
    }

    [Fact]
    public void ATestOfABitTypeIsAnError()
    {
        var directory = TestPaths.NewTempDirectory();
        ProjectTemplate.Create(directory, "test");
        File.WriteAllText(Path.Combine(directory, "types", "N.yaml"), Node);
        File.WriteAllText(Path.Combine(directory, "tests", "t.yaml"), "- {name: bits, type: N, hex: \"40\"}\n");
        var project = FormatProject.Load(directory);
        Assert.Contains(project.Diagnostics, d => d.Severity == Severity.Error && d.Message.Contains("is made of bits", StringComparison.Ordinal));
    }

    [Fact]
    public void TheFixtureProjectIsClean()
    {
        var project = FormatProject.Load(TestPaths.BitStreams);
        Assert.DoesNotContain(project.Diagnostics, d => d.Severity != Severity.Info);
    }
}

/// <summary>Random and default values, fuzzing of the four stream formats, virtual fields, and what bit definitions are left out of.</summary>
public class BitFuzzTests
{
    private static readonly FormatProject Project = FormatProject.Load(TestPaths.BitStreams);

    public static IEnumerable<object[]> Wrappers =>
    [
        ["RleBlockTest"],
        ["RleBiomeTest"],
        ["LightDataTest"],
        ["HeightmapTest"],
    ];

    /// <summary>The RLE (blocks and biomes), light and heightmap streams of the MCCS world format: 200 random values round-trip.</summary>
    [Theory]
    [MemberData(nameof(Wrappers))]
    public void RandomStreamsRoundTrip(string type)
    {
        var results = Simulator.Fuzz(Project, [Project.Find(type)!], 1, 200).ToList();
        Assert.True(results.Count >= 150, $"{type}: only {results.Count} of 200 seeds gave a value");
        var failures = results.Where(r => !r.Success).Select(r => $"{r.Type}: {string.Join("; ", r.Diagnostics)}").ToList();
        Assert.True(failures.Count == 0, string.Join("\n", failures.Take(3)));
    }

    [Fact]
    public void RandomTexturesRoundTrip()
    {
        // A texture block has no wrapper with a region of its own: a total array of structs in bytes.
        foreach (var type in new[] { "TextureBlockTest", "TextureCubeTest" })
        {
            var results = Simulator.Fuzz(Project, [Project.Find(type)!], 1, 200).ToList();
            Assert.True(results.Count >= 150, $"{type}: only {results.Count} of 200 seeds gave a value");
            var failures = results.Where(r => !r.Success).Select(r => $"{r.Type}: {string.Join("; ", r.Diagnostics)}").ToList();
            Assert.True(failures.Count == 0, string.Join("\n", failures.Take(3)));
        }
    }

    [Fact]
    public void RandomValuesOfAStreamAddUpToTheTotal()
    {
        var codec = new Codec(Project);
        for (var seed = 0; seed < 20; seed++)
        {
            var value = new RandomValues(Project, seed).Generate(new NamedRef("RleBiomeTest"));
            var weight = 0L;
            var context = new ValueContext(Project, false);
            foreach (var node in value!["runs"]!["nodes"]!.AsArray())
            {
                var marker = Number(node!["marker"]);
                weight += (long)(marker == 0 ? Number(node["count"]) : marker == 2 ? 1 : marker == 3 ? 2 : Number(node["count"]));
            }

            Assert.Equal(64, weight);
            Assert.True(codec.Encode("RleBiomeTest", value).Success);
            Assert.NotNull(context);
        }
    }

    [Fact]
    public void FuzzSkipsASeedWhenNoValueFits()
    {
        // A total of 5 with elements that always weigh 2 can't be met by whole elements.
        var project = FormatProject.InMemory(
        [
            DslReader.Read("struct: Two\nweight: 2\nfields:\n  - {name: a, type: {uint: 2}}\n".Replace("\n", "\n"), "t.yaml", [])!,
            DslReader.Read("struct: Odd\nfields:\n  - {name: r, type: {bits: {array: Two, total: 5}, fill: 0xb4, always: true}}\n".Replace("\n", "\n"), "t.yaml", [])!,
        ]);
        Validator.Validate(project);
        Assert.DoesNotContain(project.Diagnostics, d => d.Severity == Severity.Error);
        Assert.Throws<NoRandomValueException>(() => new RandomValues(project, 1).Generate(new NamedRef("Odd")));
        // Every seed is skipped: that is no test at all, so it fails (and is told how many seeds were skipped).
        var skipped = new List<(string Type, int Count)>();
        var results = Simulator.Fuzz(project, [project.Find("Odd")!], 1, 20, (type, count) => skipped.Add((type, count))).ToList();
        var failure = Assert.Single(results);
        Assert.False(failure.Success);
        Assert.Contains("No random value fits (all 20 seeds skipped)", failure.Diagnostics.Select(d => d.Message));
        Assert.Equal([("Odd", 20)], skipped);
    }

    [Fact]
    public void AFuzzCaseFailsWhenEverySeedIsSkipped()
    {
        var directory = TestPaths.NewTempDirectory();
        ProjectTemplate.Create(directory, "test");
        File.WriteAllText(Path.Combine(directory, "types", "Two.yaml"), "struct: Two\nweight: 2\nfields:\n  - {name: a, type: {uint: 2}}\n");
        File.WriteAllText(Path.Combine(directory, "types", "Odd.yaml"), "struct: Odd\nfields:\n  - {name: r, type: {bits: {array: Two, total: 5}, fill: 0xb4, always: true}}\n");
        File.WriteAllText(Path.Combine(directory, "types", "Even.yaml"), "struct: Even\nfields:\n  - {name: r, type: {bits: {array: Two, total: 6}, fill: 0xb4, always: true}}\n");
        File.WriteAllText(Path.Combine(directory, "tests", "t.yaml"),
            "- {name: odd, type: Odd, fuzz: {iterations: 20}}\n- {name: even, type: Even, fuzz: {iterations: 20}}\n");
        var project = FormatProject.Load(directory);
        Assert.DoesNotContain(project.Diagnostics, d => d.Severity == Severity.Error);
        var results = TestRunner.Run(project).ToDictionary(r => r.Case.Name);
        Assert.True(results["even"].Passed, results["even"].Summary);
        var odd = Assert.Single(results["odd"].Failures);
        Assert.Equal(CaseFailureKind.Fuzz, odd.Kind);
        Assert.Equal("Odd: no random value fits (all 20 seeds skipped)", odd.Message);
    }

    /// <summary>A whole number of a random value, whichever type it has.</summary>
    private static decimal Number(JsonNode? value) => decimal.Parse(value!.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public void RunsOfEightOrMoreAreFuzzed()
    {
        // Counts of 8 or more take a second group of the bitvar. A count that is also the length of a list that is not there
        // (the repeat count of an RLE run, the step count of a heightmap node) is not kept small.
        var runs = 0;
        var steps = 0;
        var lists = 0;
        for (var seed = 0; seed < 100; seed++)
        {
            var rle = new RandomValues(Project, seed).Generate(new NamedRef("RleBlockTest"));
            foreach (var node in rle!["runs"]!["nodes"]!.AsArray())
                if (Number(node!["marker"]) == 1 && Number(node["count"]) >= 8) runs++;
            var heightmap = new RandomValues(Project, seed).Generate(new NamedRef("HeightmapTest"));
            foreach (var item in heightmap!["heightmap"]!["nodes"]!.AsArray())
            {
                var node = item!.AsObject();
                var marker = Number(node["marker"]);
                if (marker == 0 && Number(node["count"]) >= 8) runs++;
                if (marker == 1 && Number(node["stepCount"]) >= 8) steps++;
                // The lists of a node, whose counts are lengths, stay short.
                if (marker >= 2) lists += Number(node["n"]) >= 8 ? 1 : 0;
            }
        }

        Assert.True(runs > 0, "no run of 8 or more cells was made up");
        Assert.True(steps > 0, "no staircase of 8 or more steps was made up");
        Assert.Equal(0, lists);
    }

    [Fact]
    public void DefaultValuesOfBitTypes()
    {
        var defaults = new DefaultValues(Project);
        Assert.False((bool)defaults.Generate(new BitRef())!);
        Assert.Equal(0L, (long)defaults.Generate(new BitIntRef("3"))!);
        Assert.Equal(-4L, (long)defaults.Generate(new BitIntRef("3", false, 4))!);
    }

    [Fact]
    public void VirtualFieldsAreEvaluatedWhenDecodingButNotOnTheWire()
    {
        var codec = new Codec(Project);
        var decoded = codec.Decode("TextureBlock(70)", FormatStudio.Simulation.Hex.Parse("46 01"));
        Assert.True(decoded.Success, string.Join("\n", decoded.Diagnostics));
        var run = decoded.Value!["runs"]![0]!;
        Assert.Null(run["count"]);
        Assert.Equal(1L, (long)run["high"]!);
        // The count (high << 6 | low = 70) is what the total counts: 70 cells in two bytes.
        Assert.Equal(2, decoded.Consumed);
    }

    [Fact]
    public void BitDefinitionsAreLeftOutOfFuzzingAndOfTheGeneratedCodesChecks()
    {
        var fuzzed = Simulator.FuzzTypes(Project).Select(s => s.Name).ToList();
        Assert.DoesNotContain("RleNode", fuzzed);
        Assert.DoesNotContain("HeightmapBits", fuzzed);
        Assert.Contains("RleBlockTest", fuzzed);
        Assert.Contains("TextureRun", fuzzed);
        var standalone = GeneratedCodeVerifier.StandaloneTypes(Project).Select(t => t.Name).ToList();
        Assert.DoesNotContain("HeightmapBits", standalone);
        Assert.DoesNotContain("LightNode", standalone);
        Assert.DoesNotContain("LightArbitrary", standalone);
        Assert.Contains("HeightmapTest", standalone);
        Assert.Contains("TextureRun", standalone);
    }

    internal static CodegenTarget TargetOf(string generator, JsonObject? extra = null)
    {
        var options = generator switch
        {
            "java-stream" => new JsonObject { ["package"] = "generated.test" },
            "c" => new JsonObject(),
            _ => new JsonObject { ["namespace"] = "Generated.Test" },
        };
        foreach (var (key, value) in extra ?? []) options[key] = value?.DeepClone();
        return new CodegenTarget { Name = generator, Generator = generator, Output = "generated", Options = options };
    }

    [Fact]
    public void TheCGeneratorStillRefusesTheBitDefinitionsOfTheFixtureProject()
    {
        const string generator = "c";
        var output = CodeGeneration.Generate(Project, TargetOf(generator));
        var errors = output.Diagnostics.Where(d => d.Severity == Severity.Error).Select(d => d.Message).ToList();
        Assert.NotEmpty(errors);
        Assert.All(errors, e => Assert.Contains($"is not supported by the {generator} generator yet", e, StringComparison.Ordinal));
        // The definitions without bit constructs are still generated (RleRuns is bit-only, TextureRun has a weight and a virtual field).
        Assert.Contains(errors, e => e.StartsWith("RleRuns:", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("TextureRun:", StringComparison.Ordinal));
        Assert.DoesNotContain(errors, e => e.StartsWith("TextureRunControl:", StringComparison.Ordinal));
        Assert.Contains(output.Files, f => f.Content.Contains("TextureRunControl", StringComparison.Ordinal));
    }

    [Fact]
    public void JavaStreamGeneratesTheWholeFixtureProject()
    {
        var output = CodeGeneration.Generate(Project, TargetOf("java-stream"));
        Assert.DoesNotContain(output.Diagnostics, d => d.Severity == Severity.Error);
        // Bit definitions read and write bits, and are no FormatSerializable; structs and variants with weights get weight().
        var node = output.FileOf("RleNode")!.Content;
        Assert.Contains("public static RleNode read(FormatBitReader reader, int width)", node, StringComparison.Ordinal);
        Assert.Contains("public void write(FormatBitWriter writer, int width)", node, StringComparison.Ordinal);
        Assert.DoesNotContain("FormatSerializable", node, StringComparison.Ordinal);
        Assert.Contains("public long weight()", node, StringComparison.Ordinal);
        Assert.Contains("public long weight()", output.FileOf("LightNode")!.Content, StringComparison.Ordinal);
        Assert.Contains("public long weight()", output.FileOf("TextureRun")!.Content, StringComparison.Ordinal);
        // The region is the only place where bytes meet bits.
        Assert.Contains("new FormatBitReader(reader)", output.FileOf("RleRegion")!.Content, StringComparison.Ordinal);
        Assert.Contains(output.Files, f => f.Path.EndsWith("/FormatBitReader.java", StringComparison.Ordinal));
        Assert.Contains(output.Files, f => f.Path.EndsWith("/FormatBitWriter.java", StringComparison.Ordinal));
        // A field called base and conditional fields in the weight and the counts.
        var heightmap = output.FileOf("HeightmapNode")!.Content;
        Assert.Contains("result.base = ", heightmap, StringComparison.Ordinal);
        Assert.Contains("(this.stepCount != null ? (long) this.stepCount : 0L)", heightmap, StringComparison.Ordinal);
        Assert.Contains("reader.checkCount((result.n != null ? (long) result.n : 0L), 0)", heightmap, StringComparison.Ordinal);
    }

    [Fact]
    public void ProjectsWithoutBitConstructsGenerateTheSameWithOrWithoutBitDefinitions()
    {
        // Plain and Bytes don't use bits: what C and C# generate for them doesn't depend on a bit definition elsewhere in the project
        // (C reports the definition that uses bits; C# generates it).
        var plain = new[] { "struct: Plain\nfields:\n  - a: u8\n  - b: u16\n", "struct: Bytes\nfields:\n  - n: u8\n  - data: \"u8[n]\"\n" };
        var bit = "struct: Flags\nfields:\n  - {name: r, type: {bits: {array: bit, length: 8}, fill: 0xb4, always: true}}\n";
        FormatProject Make(bool withBits)
        {
            var definitions = plain.Select(t => DslReader.Read(t, "t.yaml", [])!).ToList();
            if (withBits) definitions.Add(DslReader.Read(bit, "t.yaml", [])!);
            return FormatProject.InMemory(definitions);
        }

        foreach (var generator in new[] { "csharp", "csharp-stream", "c" })
        {
            var without = CodeGeneration.Generate(Make(false), TargetOf(generator));
            var with = CodeGeneration.Generate(Make(true), TargetOf(generator));
            Assert.DoesNotContain(without.Diagnostics, d => d.Severity == Severity.Error);
            if (generator == "c") Assert.Single(with.Diagnostics, d => d.Severity == Severity.Error && d.Message.StartsWith("Flags:", StringComparison.Ordinal));
            else Assert.DoesNotContain(with.Diagnostics, d => d.Severity == Severity.Error);
            foreach (var file in without.Files)
            {
                var other = with.Files.FirstOrDefault(f => f.Path == file.Path);
                Assert.True(other != null, $"{generator}: {file.Path} is missing");
                Assert.Equal(file.Content, other!.Content);
            }
        }
    }

    // ------------------------------------------------------------------ the generated Java

    private static JsonObject JavaOptions(string unsigned, string collections) => new() { ["unsigned"] = unsigned, ["collections"] = collections };

    [Fact]
    public void GeneratedJavaMatchesTheSimulator() => CodegenTests.AssertMatchesSimulator(Project, "java-stream", 40);

    [Theory]
    [MemberData(nameof(CodegenTests.JavaVariants), MemberType = typeof(CodegenTests))]
    public void GeneratedJavaOptionsMatchTheSimulator(string unsigned, string collections) =>
        CodegenTests.AssertMatchesSimulator(Project, "java-stream", 25, JavaOptions(unsigned, collections));

    [Theory]
    [InlineData("list")]
    [InlineData("array")]
    public void GeneratedJavaRecordsMatchTheSimulator(string collections) =>
        CodegenTests.AssertMatchesSimulator(Project, "java-stream", 25, new JsonObject { ["records"] = true, ["collections"] = collections });

    /// <summary>The fixture has u16 values, which <c>unsigned: checked</c> rejects above 32767: a project of bit types only.</summary>
    [Theory]
    [InlineData("list")]
    [InlineData("array")]
    public void GeneratedJavaCheckedUnsignedMatchesTheSimulator(string collections)
    {
        var project = FormatProject.InMemory(
        [
            DslReader.Read("struct: Wide\nfields:\n  - {name: a, type: {uint: 40}}\n  - {name: b, type: {bitvar: 7, max: 40}}\n  - {name: c, type: {int: 33}}\n  - {name: d, type: {uint: 31}}\n  - {name: e, type: {uint: 3, excess: 4}}\n  - {name: f, type: bit}\n", "t.yaml", [])!,
            DslReader.Read("struct: Holder\nfields:\n  - {name: w, type: {bits: Wide, fill: 0xb4, always: true}}\n", "t.yaml", [])!,
        ]);
        Assert.DoesNotContain(project.Diagnostics, d => d.Severity == Severity.Error);
        CodegenTests.AssertMatchesSimulator(project, "java-stream", 40, JavaOptions("checked", collections));
        CodegenTests.AssertMatchesSimulator(project, "java-stream", 40, new JsonObject { ["records"] = true, ["unsigned"] = "checked", ["collections"] = collections });
        // The 64-bit unsigned ones keep their bits in a long, which checked mode refuses to make negative.
        var sixtyFour = FormatProject.InMemory(
        [
            DslReader.Read("struct: Huge\nfields:\n  - {name: a, type: {uint: 64}}\n  - {name: b, type: {bitvar: 7, max: 64}}\n", "t.yaml", [])!,
        ]);
        var code = CodeGeneration.Generate(sixtyFour, TargetOf("java-stream", JavaOptions("checked", collections))).FileOf("Huge")!.Content;
        Assert.Contains("doesn't fit a long", code, StringComparison.Ordinal);
        Assert.Contains("must not be negative", code, StringComparison.Ordinal);
    }

    [Fact]
    public void GeneratedJavaChecksRangesOfBitIntegers()
    {
        var project = FormatProject.InMemory(
        [
            DslReader.Read("struct: Small\nfields:\n  - {name: a, type: {uint: 5}, min: 2, max: 20}\n  - {name: b, type: {bitvar: 3}, max: 9}\n", "t.yaml", [])!,
            DslReader.Read("struct: Holder\nfields:\n  - {name: s, type: {bits: Small, fill: 0xb4, always: true}}\n", "t.yaml", [])!,
        ]);
        Assert.DoesNotContain(project.Diagnostics, d => d.Severity == Severity.Error);
        var output = CodeGeneration.Generate(project, TargetOf("java-stream", new JsonObject { ["validateRanges"] = true }));
        Assert.DoesNotContain(output.Diagnostics, d => d.Severity == Severity.Error);
        var small = output.FileOf("Small")!.Content;
        Assert.Contains("Small.a is out of range", small, StringComparison.Ordinal);
        Assert.Contains("Small.b is out of range", small, StringComparison.Ordinal);
        CodegenTests.AssertMatchesSimulator(project, "java-stream", 30, new JsonObject { ["validateRanges"] = true });
    }

    [Fact]
    public void GeneratedJavaChecksRangesOfUnsigned64BitIntegersAsUnsigned()
    {
        // A 64-bit unsigned bit integer or bitvar compares like a u64, not signed: 0xFFFF_FFFF_FFFF_FFFF is above any max, not below any min.
        var project = Folder(
            "- {name: ok, type: Holder, hex: \"00 00 00 00 00 00 00 05 B4\"}\n" +
            "- {name: low, type: Holder, hex: \"00 00 00 00 00 00 00 01 B4\", expect: {fails: decode}}\n" +
            "- {name: high, type: Holder, hex: \"00 00 00 00 00 00 00 0B B4\", expect: {fails: decode}}\n" +
            "- {name: huge, type: Holder, hex: \"FF FF FF FF FF FF FF FF B4\", expect: {fails: decode}}\n",
            ("R.yaml", "struct: R\nfields:\n  - {name: a, type: {uint: 64}, min: 2, max: 10}\n"),
            ("Holder.yaml", "struct: Holder\nfields:\n  - {name: r, type: {bits: R, fill: 0xb4, always: true}}\n"),
            ("U64.yaml", "struct: U64\nfields:\n  - {name: a, type: u64, min: 2, max: 10}\n"));
        var target = TargetOf("java-stream", new JsonObject { ["validateRanges"] = true });
        var code = CodeGeneration.Generate(project, target).FileOf("R")!.Content;
        // The same comparisons as for a u64 field.
        var u64 = CodeGeneration.Generate(project, target).FileOf("U64")!.Content;
        Assert.Contains("Long.compareUnsigned(result.a, 2L) < 0", u64, StringComparison.Ordinal);
        Assert.Contains("R.a is out of range", code, StringComparison.Ordinal);
        Assert.Contains("compareUnsigned(", code, StringComparison.Ordinal);
        Assert.Contains("10L) > 0", code, StringComparison.Ordinal);
        Assert.Contains("2L) < 0", code, StringComparison.Ordinal);
        var bitvar = CodeGeneration.Generate(InMemory("struct: V\nfields:\n  - {name: b, type: {bitvar: 3, max: 64}, max: 10}\n"), target).FileOf("V")!.Content;
        Assert.Contains("Long.compareUnsigned(", bitvar, StringComparison.Ordinal);
        Assert.Contains("V.b is out of range", bitvar, StringComparison.Ordinal);

        var tools = TargetTools.Find();
        if (tools.Java == null) Assert.Skip(JavaToolchain.Missing);
        var results = TargetRunner.Run(project, target, tools).ToDictionary(r => r.Id);
        // The simulator only warns about a range on decode; the generated code throws.
        foreach (var name in new[] { "ok", "low", "high", "huge" })
            Assert.True(results[$"t/{name} [java-stream]"].Passed, results[$"t/{name} [java-stream]"].Describe());
    }

    internal static FormatProject InMemory(params string[] definitions)
    {
        var project = FormatProject.InMemory(definitions.Select(yaml => DslReader.Read(yaml, "t.yaml", [])!));
        Assert.DoesNotContain(project.Diagnostics, d => d.Severity == Severity.Error);
        return project;
    }

    /// <summary>A project in a folder with the given types and the cases of <c>tests/t.yaml</c>, for the golden vectors of the generated Java.</summary>
    internal static FormatProject Folder(string tests, params (string File, string Text)[] types)
    {
        var directory = TestPaths.NewTempDirectory();
        ProjectTemplate.Create(directory, "test", endian: "big");
        foreach (var (file, text) in types) File.WriteAllText(Path.Combine(directory, "types", file), text);
        File.WriteAllText(Path.Combine(directory, "tests", "t.yaml"), tests);
        var project = FormatProject.Load(directory);
        Assert.DoesNotContain(project.Diagnostics, d => d.Severity == Severity.Error);
        return project;
    }

    private static List<CaseResult> RunJava(FormatProject project)
    {
        var tools = TargetTools.Find();
        if (tools.Java == null) Assert.Skip(JavaToolchain.Missing);
        return TargetRunner.Run(project, TargetOf("java-stream"), tools).ToList();
    }

    [Fact]
    public void ARecordComponentCalledWeightIsRenamedOnlyInStructsWithAWeightMethod()
    {
        var project = InMemory(
            "struct: Item\nfields:\n  - {name: weight, type: f32}\n  - {name: name, type: u8}\n",
            "struct: Heavy\nweight: \"weight + 1\"\nfields:\n  - {name: weight, type: {uint: 2}}\n",
            "struct: Holder\nfields:\n  - {name: r, type: {bits: {array: Heavy, total: 6}, fill: 0xb4, always: true}}\n");
        var records = CodeGeneration.Generate(project, TargetOf("java-stream", new JsonObject { ["records"] = true }));
        Assert.DoesNotContain(records.Diagnostics, d => d.Severity == Severity.Error);
        // Without a weight method nothing clashes, so the component keeps its name (as before bit regions existed).
        Assert.Contains("public record Item(float weight, int name)", records.FileOf("Item")!.Content, StringComparison.Ordinal);
        var heavy = records.FileOf("Heavy")!.Content;
        Assert.Contains("public record Heavy(int weightValue)", heavy, StringComparison.Ordinal);
        Assert.Contains("public long weight()", heavy, StringComparison.Ordinal);
        Assert.Contains("this.weightValue()", heavy, StringComparison.Ordinal);
        var classes = CodeGeneration.Generate(project, TargetOf("java-stream"));
        Assert.Contains("public float weight;", classes.FileOf("Item")!.Content, StringComparison.Ordinal);
        Assert.Contains("public int weight;", classes.FileOf("Heavy")!.Content, StringComparison.Ordinal);
        CodegenTests.AssertMatchesSimulator(project, "java-stream", 30, new JsonObject { ["records"] = true });
        CodegenTests.AssertMatchesSimulator(project, "java-stream", 30);
    }

    [Fact]
    public void ANegativeWeightIsADataErrorInTheGeneratedJavaLikeInTheSimulator()
    {
        var project = Folder(
            "- {name: negative, type: Negatives, hex: \"16 00\", expect: {error: \"which is not a non-negative integer\", fails: decode}}\n" +
            "- {name: huge, type: Huges, hex: \"76\", expect: {error: \"which is not a non-negative integer\", fails: decode}}\n" +
            "- {name: fine, type: Fine, value: {r: [{a: 2}, {a: 1}]}, hex: \"9B\"}\n",
            ("NW.yaml", "struct: NW\nweight: \"a - 2\"\nfields:\n  - {name: a, type: {uint: 3}}\n"),
            ("Negatives.yaml", "alias: Negatives\ntype: {bits: {array: NW, total: 3}}\n"),
            // 3 * 1000000000 is above Integer.MAX_VALUE: it would reach the total exactly if the weight were not checked.
            ("HW.yaml", "struct: HW\nweight: \"a * 1000000000\"\nfields:\n  - {name: a, type: {uint: 3}}\n"),
            ("Huges.yaml", "alias: Huges\ntype: {bits: {array: HW, total: 3000000000}}\n"),
            ("PW.yaml", "struct: PW\nweight: \"a + 1\"\nfields:\n  - {name: a, type: {uint: 2}}\n"),
            ("Fine.yaml", "struct: Fine\nfields:\n  - {name: r, type: {bits: {array: PW, total: 5}, fill: 0xb4, always: true}}\n"));
        var generated = CodeGeneration.Generate(project, TargetOf("java-stream"));
        Assert.DoesNotContain(generated.Diagnostics, d => d.Severity == Severity.Error);
        // Both loops (the reader and the writer of an array with a total) check every weight.
        var fine = generated.FileOf("Fine")!.Content;
        Assert.Equal(2, fine.Split("which is not a non-negative integer", StringSplitOptions.None).Length - 1);
        Assert.Contains("> Integer.MAX_VALUE", fine, StringComparison.Ordinal);
        var results = RunJava(project);
        var negative = results.Single(r => r.Id == "t/negative [java-stream]");
        Assert.True(negative.Passed, negative.Describe());
        var huge = results.Single(r => r.Id == "t/huge [java-stream]");
        Assert.True(huge.Passed, huge.Describe());
        // The simulator agrees: both halves of the range are data errors there.
        var simulated = TestRunner.Run(project).ToDictionary(r => r.Case.Name);
        Assert.True(simulated["negative"].Passed, simulated["negative"].Describe());
        Assert.True(simulated["huge"].Passed, simulated["huge"].Describe());
        var fineResult = results.Single(r => r.Id == "t/fine [java-stream]");
        Assert.True(fineResult.Passed, fineResult.Describe());
    }

    [Fact]
    public void RunningCasesAgainstJavaDoesNotChangeTheProject()
    {
        // The wrappers of the region aliases are part of a copy, so that a project in use elsewhere never sees them.
        var project = Folder(
            "- {name: ok, type: Region, hex: \"16\", value: {a: 0}}\n",
            ("PW.yaml", "struct: PW\nfields:\n  - {name: a, type: {uint: 3}}\n"),
            ("Region.yaml", "alias: Region\ntype: {bits: PW, fill: 0xb4, always: true}\n"));
        var before = project.Types.Keys.Order(StringComparer.Ordinal).ToList();
        var results = RunJava(project);
        Assert.True(results.Single(r => r.Id == "t/ok [java-stream]").Passed, results.Single().Describe());
        Assert.Equal(before, project.Types.Keys.Order(StringComparer.Ordinal).ToList());
        Assert.DoesNotContain(project.Types.Keys, name => name.StartsWith("FsRegion_", StringComparison.Ordinal));
    }

    [Fact]
    public void ADefinitionNamedLikeAWrapperIsNeitherReplacedNorRemoved()
    {
        var project = Folder(
            "- {name: ok, type: Region, hex: \"16\"}\n",
            ("PW.yaml", "struct: PW\nfields:\n  - {name: a, type: {uint: 3}}\n"),
            ("Region.yaml", "alias: Region\ntype: {bits: PW, fill: 0xb4, always: true}\n"),
            ("FsRegion_Region.yaml", "struct: FsRegion_Region\nfields:\n  - {name: mine, type: u8}\n"));
        var mine = project.Find("FsRegion_Region");
        var exception = Assert.Throws<GeneratedCodeException>(() => TargetRunner.Run(project, TargetOf("java-stream"), TargetTools.Find()));
        Assert.Contains("FsRegion_Region", exception.Message, StringComparison.Ordinal);
        Assert.Same(mine, project.Find("FsRegion_Region"));
    }

    [Fact]
    public void ACaseWithoutAWeightThrowsADataErrorNotAnUnsupportedOperation()
    {
        // The validator doesn't let such a variant be an element of an array with a total, so weight() is never called by generated code;
        // if it is, it is a data error like in the simulator, not a RuntimeException.
        var project = InMemory(
            "variant: Half\ntag: {uint: 1}\ncases:\n  - {name: a, tag: 0, type: {uint: 2}, weight: 1}\n  - {name: b, tag: 1}\n",
            "variant: Whole\ntag: {uint: 1}\ncases:\n  - {name: a, tag: 0, type: {uint: 2}, weight: 1}\n  - {name: b, tag: 1, weight: 2}\n",
            "struct: Holder\nfields:\n  - {name: h, type: {bits: Half, fill: 0xb4, always: true}}\n  - {name: w, type: {bits: Whole, fill: 0xb4, always: true}}\n");
        var output = CodeGeneration.Generate(project, TargetOf("java-stream"));
        Assert.DoesNotContain(output.Diagnostics, d => d.Severity == Severity.Error);
        var half = output.FileOf("Half")!.Content;
        Assert.Contains("public long weight() throws FormatDataException {", half, StringComparison.Ordinal);
        Assert.Contains("throw new FormatDataException(\"Case b of Half has no weight; add 'weight:' to it\");", half, StringComparison.Ordinal);
        Assert.DoesNotContain("UnsupportedOperationException", half, StringComparison.Ordinal);
        Assert.Contains("public long weight() {", output.FileOf("Whole")!.Content, StringComparison.Ordinal);
        CodegenTests.AssertMatchesSimulator(project, "java-stream", 20);
    }

    [Fact]
    public void ConstantsOfBitTypesAreGeneratedAndChecked()
    {
        var project = Folder(
            "- {name: constants, type: Holder, value: {r: {x: 9}}, hex: \"BE A5 90\"}\n",
            ("C.yaml", "struct: C\nfields:\n  - {name: magic, type: {uint: 3}, const: 5}\n  - {name: flag, type: bit, const: true}\n" +
                       "  - {name: signed, type: {int: 5}, const: -3}\n  - {name: biased, type: {uint: 3, excess: 4}, const: -2}\n" +
                       "  - {name: group, type: {bitvar: 3}, const: 5}\n  - {name: x, type: {uint: 4}}\n"),
            ("Holder.yaml", "struct: Holder\nfields:\n  - {name: r, type: {bits: C, fill: 0, always: true}}\n"));
        var output = CodeGeneration.Generate(project, TargetOf("java-stream"));
        Assert.DoesNotContain(output.Diagnostics, d => d.Severity == Severity.Error);
        var code = output.FileOf("C")!.Content;
        Assert.Contains("if (__magic != 5) throw new FormatDataException(\"C.magic must be 5\");", code, StringComparison.Ordinal);
        Assert.Contains("if (__flag != true)", code, StringComparison.Ordinal);
        Assert.Contains("if (__signed != -3)", code, StringComparison.Ordinal);
        Assert.Contains("if (__biased != -2)", code, StringComparison.Ordinal);
        CodegenTests.AssertMatchesSimulator(project, "java-stream", 20);
        CodegenTests.AssertMatchesSimulator(project, "java-stream", 20, new JsonObject { ["records"] = true, ["unsigned"] = "checked" });
        var results = RunJava(project);
        Assert.True(results.Single(r => r.Id == "t/constants [java-stream]").Passed);
    }

    [Fact]
    public void AnUnsigned32ArgumentAboveIntegerMaxValueReachesTheGeneratedJavaUnchanged()
    {
        // The harness passes the arguments to read and write by reflection, as long literals: 4294967295 is no int literal.
        var project = Folder(
            "- {name: big, type: \"Big(4294967295)\", value: {a: 1, b: 2}, hex: \"01 02\"}\n" +
            "- {name: small, type: \"Big(3)\", value: {a: 1}, hex: \"01\"}\n",
            ("Big.yaml", "struct: Big\nparams: {n: u32}\nfields:\n  - {name: a, type: u8}\n  - {name: b, type: u8, if: \"n > 4000000000\"}\n"));
        var results = RunJava(project);
        foreach (var name in new[] { "big", "small" })
        {
            var result = results.Single(r => r.Id == $"t/{name} [java-stream]");
            Assert.True(result.Passed, result.Describe());
        }
    }

    /// <summary>The golden vectors (and negative cases) of the fixture's tests, run through the generated Java: bytes in, the same bytes out, or an error.</summary>
    [Fact]
    public void GoldenVectorsRunAgainstTheGeneratedJava()
    {
        var tools = TargetTools.Find();
        if (tools.Java == null) Assert.Skip(JavaToolchain.Missing);
        var results = TargetRunner.Run(Project, TargetOf("java-stream"), tools).ToDictionary(r => r.Id);
        var failed = results.Values.Where(r => !r.Passed && !r.Skipped).Select(r => $"{r.Case.Name}: {r.Describe()}").ToList();
        Assert.True(failed.Count == 0, $"{failed.Count} cases fail:\n" + string.Join("\n", failed.Take(10)));
        // Parameterized regions run by reflection, the aliases of regions through wrapper structs; only failing to encode is left to the simulator.
        foreach (var name in new[] { "rle/R5", "rle/R14", "rle/D3-non-canonical", "rle/D5-bytes-after-the-region", "rle/D4-padding-flipped", "rle/overshoot-decode", "rle/width-64", "rle/width-0", "bits/B11-mixed", "bits/uint64", "bits/int64-min", "bits/B8-bitvar3-4096", "heightmap/overshoot-decode", "light/overshoot-decode" })
            Assert.True(results[$"{name} [java-stream]"].Passed, $"{name}: {results[$"{name} [java-stream]"].Summary}");
        // A sized region: the length (a varint) counts the padding byte too.
        Assert.True(results["rle/sized-length-counts-the-padding [java-stream]"].Passed, results["rle/sized-length-counts-the-padding [java-stream]"].Summary);
        Assert.True(results["rle/sized-two-bytes [java-stream]"].Passed, results["rle/sized-two-bytes [java-stream]"].Summary);
        Assert.True(results.Values.Count(r => r.Passed) >= 75, results.Values.Count(r => r.Passed).ToString());
        Assert.All(results.Values.Where(r => r.Skipped), r => Assert.Contains("failing to encode", r.Summary, StringComparison.Ordinal));
    }
}
