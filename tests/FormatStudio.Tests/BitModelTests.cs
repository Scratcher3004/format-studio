using System.Text.Json.Nodes;
using FormatStudio.Codegen;
using FormatStudio.Dsl;
using FormatStudio.Model;
using FormatStudio.Projects;
using FormatStudio.Simulation;

namespace FormatStudio.Tests;

/// <summary>
/// The model and the DSL of bit regions: <c>bit</c>, <c>{uint: n}</c>, <c>{int: n}</c>, <c>excess</c>, <c>{bitvar: g}</c>,
/// <c>{bits: T}</c>, <c>total</c> arrays, <c>weight</c>, <c>virtual</c> fields and bit tags: reading, writing, the validator's plumbing,
/// and that the simulator and the generators say plainly that they don't support them yet.
/// </summary>
public class BitModelTests
{
    private static TypeDef Read(string yaml)
    {
        var diagnostics = new DiagnosticBag();
        var definition = DslReader.Read(yaml, "test.yaml", diagnostics);
        Assert.True(definition != null, string.Join("\n", diagnostics));
        Assert.DoesNotContain(diagnostics, d => d.Severity != Severity.Info);
        return definition!;
    }

    /// <summary>Writing and reading again gives the same text and an equal definition.</summary>
    private static string AssertStable(TypeDef definition)
    {
        var text = DslWriter.Write(definition);
        Assert.Equal(text, DslWriter.Write(Read(text)));
        return text;
    }

    private static List<string> Errors(params string[] definitions) => Messages(Severity.Error, definitions);

    private static List<string> Messages(Severity severity, params string[] definitions)
    {
        var parsed = definitions.Select(yaml => DslReader.Read(yaml, "test.yaml", []) ?? throw new InvalidOperationException(yaml));
        var project = FormatProject.InMemory(parsed);
        Validation.Validator.Validate(project);
        return project.Diagnostics.Where(d => d.Severity == severity).Select(d => d.Message).ToList();
    }

    // ------------------------------------------------------------------ type expressions

    [Fact]
    public void BitIsABareTypeName()
    {
        Assert.Equal(new BitRef(), TypeExpressions.Parse("bit"));
        Assert.Equal("bit", TypeExpressions.TryFormat(new BitRef()));
        Assert.Equal(new ArrayRef(new BitRef(), new LengthSpec(LengthKind.Fixed, Fixed: 8)), TypeExpressions.Parse("bit[8]"));
        Assert.Equal("bit[8]", TypeExpressions.TryFormat(TypeExpressions.Parse("bit[8]")));
        Assert.Equal(new OptionalRef(new BitRef()), TypeExpressions.Parse("bit?"));
        Assert.Equal(new BitRef(), DslReader.ReadType("bit"));
        // Only the exact name is reserved.
        Assert.Equal(new NamedRef("bits"), TypeExpressions.Parse("bits"));
        Assert.Equal(new NamedRef("bitvar"), TypeExpressions.Parse("bitvar"));
        Assert.Equal(new NamedRef("Bit"), TypeExpressions.Parse("Bit"));
        Assert.Equal(new NamedRef("lib.bit"), TypeExpressions.Parse("lib.bit"));
    }

    [Fact]
    public void TheOtherBitTypesHaveNoShortForm()
    {
        Assert.Null(TypeExpressions.TryFormat(new BitIntRef("3")));
        Assert.Null(TypeExpressions.TryFormat(new BitIntRef("3", Signed: true)));
        Assert.Null(TypeExpressions.TryFormat(new BitIntRef("3", Excess: 4)));
        Assert.Null(TypeExpressions.TryFormat(new BitVarRef(3)));
        Assert.Null(TypeExpressions.TryFormat(new BitRegionRef(new NamedRef("T"))));
        Assert.Null(TypeExpressions.TryFormat(new ArrayRef(new NamedRef("T"), new LengthSpec(LengthKind.Total, Expression: "4096"))));
        Assert.Null(TypeExpressions.TryFormat(new ArrayRef(new BitIntRef("4"), new LengthSpec(LengthKind.Fixed, Fixed: 2))));
        Assert.Equal("{uint: 3}", DslWriter.FormatType(new BitIntRef("3")));
    }

    // ------------------------------------------------------------------ the mapping forms

    public static TheoryData<string, TypeRef> Types => new()
    {
        { "{uint: 3}", new BitIntRef("3") },
        { "{uint: 0}", new BitIntRef("0") },
        { "{int: 5}", new BitIntRef("5", true) },
        { "{uint: 3, excess: 4}", new BitIntRef("3", false, 4) },
        { "{uint: 3, excess: -4}", new BitIntRef("3", false, -4) },
        { "{uint: width}", new BitIntRef("width") },
        { "{int: \"width + 1\"}", new BitIntRef("width + 1", true) },
        { "{bitvar: 3}", new BitVarRef(3) },
        { "{bitvar: 3, max: 32}", new BitVarRef(3) },
        { "{bitvar: 7, max: 64}", new BitVarRef(7, 64) },
        { "{bits: Inner}", new BitRegionRef(new NamedRef("Inner")) },
        { "{bits: Inner, fill: 0xb4, always: true, check: strict}", new BitRegionRef(new NamedRef("Inner"), 0xb4, true, PaddingCheck.Strict) },
        { "{bits: Inner, fill: 180, always: false, check: ignore}", new BitRegionRef(new NamedRef("Inner"), 0xb4, false, PaddingCheck.Ignore) },
        { "{bits: Inner, fill: zero}", new BitRegionRef(new NamedRef("Inner")) },
        { "{bits: {uint: 4}}", new BitRegionRef(new BitIntRef("4")) },
        { "{bits: \"RleRuns(4096, 3)\", fill: 0xb4, always: true}", new BitRegionRef(new NativeRef("RleRuns", ["4096", "3"]), 0xb4, true) },
        { "{bits: {array: LightNode, total: 4096}, fill: 0xb4, always: true, check: strict}", new BitRegionRef(
            new ArrayRef(new NamedRef("LightNode"), new LengthSpec(LengthKind.Total, Expression: "4096")), 0xb4, true, PaddingCheck.Strict) },
        { "{array: RleNode, total: cells}", new ArrayRef(new NamedRef("RleNode"), new LengthSpec(LengthKind.Total, Expression: "cells")) },
        { "{array: RleNode, total: \"cells * 2\"}", new ArrayRef(new NamedRef("RleNode"), new LengthSpec(LengthKind.Total, Expression: "cells * 2")) },
        { "{array: bit, total: 8}", new ArrayRef(new BitRef(), new LengthSpec(LengthKind.Total, Expression: "8")) },
        { "{array: {uint: 4}, length: count}", new ArrayRef(new BitIntRef("4"), new LengthSpec(LengthKind.Expression, Expression: "count")) },
        { "{array: {uint: 3, excess: 4}, length: 3}", new ArrayRef(new BitIntRef("3", false, 4), new LengthSpec(LengthKind.Fixed, Fixed: 3)) },
        { "{array: bit, length: 8}", new ArrayRef(new BitRef(), new LengthSpec(LengthKind.Fixed, Fixed: 8)) },
    };

    [Theory]
    [MemberData(nameof(Types))]
    public void BitTypesReadAndWriteBack(string text, TypeRef expected)
    {
        var type = DslReader.ReadType(text);
        Assert.Equal(expected, type);
        var written = DslWriter.FormatType(type);
        Assert.Equal(type, DslReader.ReadType(written));
        Assert.Equal(written, DslWriter.FormatType(DslReader.ReadType(written)));
    }

    [Fact]
    public void LiteralsAreNormalizedAndWrittenAsNumbers()
    {
        Assert.Equal(new BitIntRef("16"), DslReader.ReadType("{uint: 0x10}"));
        Assert.Equal(16, new BitIntRef("16").LiteralWidth);
        Assert.Null(new BitIntRef("width").LiteralWidth);
        Assert.Equal("{uint: 16}", DslWriter.FormatType(new BitIntRef("16")));
        Assert.Equal("{uint: width}", DslWriter.FormatType(new BitIntRef("width")));
        Assert.Equal("{array: T, total: 4096}", DslWriter.FormatType(new ArrayRef(new NamedRef("T"), new LengthSpec(LengthKind.Total, Expression: "4096"))));
        Assert.Equal(new ArrayRef(new NamedRef("T"), new LengthSpec(LengthKind.Total, Expression: "255")), DslReader.ReadType("{array: T, total: 0xff}"));
        Assert.Equal("{bits: T, fill: \"0xb4\", always: true, check: warn}",
            DslWriter.FormatType(new BitRegionRef(new NamedRef("T"), 0xb4, true, PaddingCheck.Warn)));
        Assert.Equal("{bits: T}", DslWriter.FormatType(new BitRegionRef(new NamedRef("T"))));
        Assert.Equal("{bitvar: 3, max: 20}", DslWriter.FormatType(new BitVarRef(3, 20)));
        Assert.Equal("{uint: 3, excess: 4}", DslWriter.FormatType(new BitIntRef("3", false, 4)));
    }

    [Fact]
    public void ModifierKeysAreNotTypeDiscriminators()
    {
        // 'excess', 'max', 'fill', 'always', 'check', 'total' and 'from' only modify the case that is named by a discriminator,
        // so every mapping that was a type before still is one.
        Assert.Equal(new StringRef(StringEncoding.Utf8, LengthSpec.Default, Max: 5), DslReader.ReadType("{string: utf8, max: 5}"));
        Assert.Equal(new StringRef(StringEncoding.Utf8, new LengthSpec(LengthKind.Fixed, Fixed: 4), StringPadding.Padded, '\0', PaddingCheck.Strict, 3),
            DslReader.ReadType("{string: utf8, length: 4, pad: zero, check: strict, max: 3}"));
        Assert.Equal(new SizedRef(new NamedRef("Foo"), new LengthSpec(LengthKind.Fixed, Fixed: 8), "00"), DslReader.ReadType("{sized: Foo, length: 8, fill: zero}"));
        Assert.Equal(new SizedRef(new NamedRef("Foo"), new LengthSpec(LengthKind.Fixed, Fixed: 8), "ff", PaddingCheck.Strict),
            DslReader.ReadType("{sized: Foo, length: 8, fill: 0xff, check: strict}"));
        Assert.Equal(new AlignRef(4, "a", "00", PaddingCheck.Strict, 3), DslReader.ReadType("{align: 4, from: a, fill: zero, check: strict, max: 3}"));
        Assert.Equal(new ArrayRef(new NamedRef("X"), new LengthSpec(LengthKind.Until, Expression: "a")), DslReader.ReadType("{array: X, until: a}"));
        Assert.Equal(new ArrayRef(new NamedRef("X"), new LengthSpec(LengthKind.Fixed, Fixed: 3)), DslReader.ReadType("{array: X, length: 3}"));
        Assert.Equal(new BytesRef(new LengthSpec(LengthKind.Prefix, new PrimitiveRef(PrimitiveKind.U8))), DslReader.ReadType("{bytes: u8}"));
        Assert.Equal(new OptionalRef(new PrimitiveRef(PrimitiveKind.U8)), DslReader.ReadType("{optional: u8}"));
        Assert.Equal(new FixedPointRef(new PrimitiveRef(PrimitiveKind.I32), 4), DslReader.ReadType("{fixed: i32, fraction: 4}"));
        Assert.IsType<MapRef>(DslReader.ReadType("{map: {key: u8, value: u8}}"));
        Assert.IsType<NativeRef>(DslReader.ReadType("{native: nbt}"));
        Assert.Equal(new NamedRef("Mode", new PrimitiveRef(PrimitiveKind.U8)), DslReader.ReadType("{type: Mode, as: u8}"));
        Assert.Equal(new NamedRef("Part", null, null, ["1"]), DslReader.ReadType("{type: Part, args: [1]}"));
        // A lone modifier key is the shorthand of a native type of that name, as before.
        foreach (var key in new[] { "excess", "max", "fill", "always", "check", "total", "from", "order" })
            Assert.Equal(new NativeRef(key, ["3"]), DslReader.ReadType($"{{{key}: 3}}"));
        Assert.Equal(new NativeRef("nbt", ["java-network"]), DslReader.ReadType("{nbt: java-network}"));
    }

    [Theory]
    [InlineData("{uint: 3, int: 3}")]
    [InlineData("{uint: 3, bitvar: 3}")]
    [InlineData("{bits: T, uint: 3}")]
    [InlineData("{array: T, bits: U}")]
    [InlineData("{int: 3, excess: 4}")]
    [InlineData("{uint: }")]
    [InlineData("{uint: [3]}")]
    [InlineData("{uint: 3, excess: four}")]
    [InlineData("{bitvar: x}")]
    [InlineData("{bitvar: 3, max: x}")]
    [InlineData("{bitvar: 4294967299}")]
    [InlineData("{bits: T, fill: 0xdead}")]
    [InlineData("{bits: T, fill: 300}")]
    [InlineData("{bits: T, always: maybe}")]
    [InlineData("{bits: T, check: sometimes}")]
    [InlineData("{bits: T, order: lsb}")]
    [InlineData("{array: T, total: 3, length: 3}")]
    [InlineData("{array: T, total: 3, until: a}")]
    [InlineData("{array: T, total: }")]
    [InlineData("{string: utf8, total: 4}")]
    [InlineData("{bytes: u8, total: 4}")]
    [InlineData("{map: {key: u8, value: u8}, total: 4}")]
    [InlineData("{sized: T, length: 4, total: 4}")]
    [InlineData("{bits: T, total: 4}")]
    public void BadBitTypesAreErrors(string text)
    {
        Assert.Throws<FormatDefinitionException>(() => DslReader.ReadType(text));
    }

    [Fact]
    public void KeysOfOtherTypesAreWarnedAbout()
    {
        // 'max' means something for strings and bitvar, but not for a bit region; the key is reported, as for any type.
        var diagnostics = new DiagnosticBag();
        var definition = DslReader.Read("struct: T\nfields:\n  - {name: a, type: {bits: T, max: 3}}\n", "t.yaml", diagnostics);
        Assert.NotNull(definition);
        Assert.Contains(diagnostics, d => d.Severity == Severity.Warning && d.Message.Contains("Unknown key 'max' in a bit region type", StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------ definitions

    private const string RleNode = """
        struct: RleNode
        params: {width: u8}
        doc: One node.
        weight: "marker < 2 ? count : (marker == 2 ? 1 : 2)"
        fields:
          - {name: marker, type: {uint: 2}}
          - {name: count, type: {bitvar: 3}, if: "marker < 2", min: 1}
          - {name: indices, type: {array: {uint: width}, length: count}, if: "marker == 0"}
          - {name: index, type: {uint: width}, if: "marker != 0"}
        """;

    [Fact]
    public void StructsKeepTheirWeightAndBitFields()
    {
        var node = Assert.IsType<StructDef>(Read(RleNode));
        Assert.Equal("marker < 2 ? count : (marker == 2 ? 1 : 2)", node.Weight);
        Assert.Equal(new BitIntRef("2"), node.Fields[0].Type);
        Assert.Equal(new BitVarRef(3), node.Fields[1].Type);
        Assert.Equal(new ArrayRef(new BitIntRef("width"), new LengthSpec(LengthKind.Expression, Expression: "count")), node.Fields[2].Type);
        Assert.Equal(new BitIntRef("width"), node.Fields[3].Type);
        var text = AssertStable(node);
        Assert.Contains("weight:", text);
        Assert.Contains("{uint: width}", text);
        Assert.Contains("{bitvar: 3}", text);
    }

    [Fact]
    public void NumbersAreWrittenAsNumbers()
    {
        var text = DslWriter.Write(Read("struct: S\nweight: 1\nfields:\n  - {name: b, type: bit}\n  - {name: items, type: {array: S, total: 8}}\n"));
        Assert.Contains("weight: 1\n", text);
        Assert.Contains("total: 8", text);
        Assert.DoesNotContain("\"", text);
        Assert.Equal("1", Assert.IsType<StructDef>(Read(text)).Weight);
    }

    [Fact]
    public void RegionsAndTotalsInAliasesAndFields()
    {
        var alias = Assert.IsType<AliasDef>(Read("alias: LightData\ndoc: 4096 nibbles\ntype: {bits: {array: LightNode, total: 4096}, fill: 0xb4, always: true, check: strict}\n"));
        Assert.Equal(new BitRegionRef(new ArrayRef(new NamedRef("LightNode"), new LengthSpec(LengthKind.Total, Expression: "4096")), 0xb4, true, PaddingCheck.Strict), alias.Target);
        AssertStable(alias);

        var holder = Assert.IsType<StructDef>(Read("""
            struct: Holder
            fields:
              - flag: bit
              - {name: sized, type: {sized: {bits: Inner, fill: 0xb4, always: true, check: strict}, length: varint32}}
              - {name: runs, type: {array: Run, total: cells}}
            """));
        Assert.Equal(new BitRef(), holder.Fields[0].Type);
        Assert.Equal(new SizedRef(new BitRegionRef(new NamedRef("Inner"), 0xb4, true, PaddingCheck.Strict),
            new LengthSpec(LengthKind.Prefix, new PrimitiveRef(PrimitiveKind.VarInt32))), holder.Fields[1].Type);
        AssertStable(holder);
        Assert.Contains("- flag: bit", DslWriter.Write(holder));
    }

    [Fact]
    public void VirtualFieldsHaveATypeAndAnExpression()
    {
        var run = Assert.IsType<StructDef>(Read("""
            struct: TextureRun
            weight: count
            fields:
              - {name: low, type: u8}
              - {name: count, type: u32, computed: "low + 1", virtual: true}
              - {name: values, type: {array: u16, length: count}}
            """));
        Assert.True(run.Fields[1].Virtual);
        Assert.False(run.Fields[0].Virtual);
        Assert.Equal("count", run.Weight);
        var text = AssertStable(run);
        Assert.Contains("virtual: true", text);
        Assert.DoesNotContain("virtual: true", text[(text.IndexOf("values", StringComparison.Ordinal))..]);
        // A virtual field is never written in the short form.
        Assert.Equal(1, text.Split("virtual").Length - 1);

        var verified = Assert.IsType<StructDef>(Read("struct: S\nfields:\n  - {name: a, type: u8}\n  - {name: b, type: u8, computed: a, virtual: true, verify: warn}\n"));
        Assert.Equal(PaddingCheck.Warn, verified.Fields[1].Verify);
        Assert.True(verified.Fields[1].Virtual);
        AssertStable(verified);

        var plain = Assert.IsType<StructDef>(Read("struct: S\nfields:\n  - {name: a, type: u8}\n  - {name: b, type: u8, computed: a, virtual: false}\n"));
        Assert.False(plain.Fields[1].Virtual);
        Assert.DoesNotContain("virtual", DslWriter.Write(plain));
    }

    [Fact]
    public void VirtualNeedsComputedAndAType()
    {
        var diagnostics = new DiagnosticBag();
        Assert.Null(DslReader.Read("struct: S\nfields:\n  - {name: a, type: u8, virtual: true}\n", "t.yaml", diagnostics));
        Assert.Contains(diagnostics, d => d.Message.Contains("'virtual' needs a 'computed' field", StringComparison.Ordinal));

        diagnostics = new DiagnosticBag();
        Assert.Null(DslReader.Read("struct: S\nfields:\n  - {name: a, computed: \"1\", virtual: true}\n", "t.yaml", diagnostics));
        Assert.Contains(diagnostics, d => d.Message.Contains("A field needs a 'type'", StringComparison.Ordinal));

        diagnostics = new DiagnosticBag();
        Assert.Null(DslReader.Read("struct: S\nfields:\n  - {name: a, type: u8, virtual: sometimes, computed: \"1\"}\n", "t.yaml", diagnostics));
        Assert.Contains(diagnostics, d => d.Message.Contains("Expected true or false for virtual", StringComparison.Ordinal));
    }

    [Fact]
    public void VariantsTagWithBitsAndWeighCases()
    {
        var variant = Assert.IsType<VariantDef>(Read("""
            variant: LightNode
            tag: {uint: 2}
            cases:
              - {name: arbitrary, tag: 0, type: LightArbitrary, weight: count}
              - {name: repeat, tag: 1, type: LightRun, weight: count}
              - {name: one, tag: 2, weight: 1}
              - {name: value, tag: 3, type: bit, weight: 1}
            """));
        Assert.Equal(new BitIntRef("2"), variant.Tag);
        Assert.Equal(["count", "count", "1", "1"], variant.Cases.Select(c => c.Weight));
        Assert.Equal(new BitRef(), variant.Cases[3].Type);
        var text = AssertStable(variant);
        Assert.Contains("tag: {uint: 2}", text);
        Assert.Contains("weight: count", text);
        Assert.Contains("weight: 1\n", text);
        Assert.DoesNotContain("weight: \"1\"", text);
    }

    [Theory]
    [InlineData("tag: {uint: width}")]
    [InlineData("tag: {int: 2}")]
    [InlineData("tag: {uint: 2, excess: 1}")]
    [InlineData("tag: {bitvar: 3}")]
    [InlineData("tag: {bits: u8}")]
    [InlineData("tag: bit")]
    public void OnlyAConstantWidthUintIsABitTag(string tag)
    {
        var diagnostics = new DiagnosticBag();
        Assert.Null(DslReader.Read($"variant: V\n{tag}\ncases:\n  - {{name: a, tag: 0}}\n", "t.yaml", diagnostics));
        Assert.Contains(diagnostics, d => d.Severity == Severity.Error);
    }

    [Fact]
    public void PacketsHaveNoWeight()
    {
        var diagnostics = new DiagnosticBag();
        var packet = DslReader.Read("packet: P\nid: 1\nweight: 1\nfields:\n  - a: u8\n", "t.yaml", diagnostics);
        Assert.Null(Assert.IsType<StructDef>(packet).Weight);
        Assert.Contains(diagnostics, d => d.Message.Contains("Unknown key 'weight' in a packet", StringComparison.Ordinal));
    }

    [Fact]
    public void FieldModifiersDontApplyToBitTypes()
    {
        var diagnostics = new DiagnosticBag();
        Assert.Null(DslReader.Read("struct: T\nfields:\n  - {name: a, type: {uint: 3}, length: 2}\n", "t.yaml", diagnostics));
        Assert.Contains(diagnostics, d => d.Message.Contains("don't apply to type uint(3)", StringComparison.Ordinal));
        // 'length' on an array of bits replaces its length, as on any array.
        var definition = Assert.IsType<StructDef>(DslReader.Read("struct: T\nfields:\n  - {name: a, type: {array: bit, length: 2}, length: 5}\n", "t.yaml", [])!);
        Assert.Equal(new ArrayRef(new BitRef(), new LengthSpec(LengthKind.Fixed, Fixed: 5)), definition.Fields[0].Type);
    }

    [Fact]
    public void NativeArgumentsCanHoldBitTypes()
    {
        // Type arguments of native types are kept as text and read back through the mapping form.
        var native = (NativeRef)DslReader.ReadType("{native: nbt, args: [\"{uint: 3, excess: 4}\"]}");
        Assert.Equal(["{uint: 3, excess: 4}"], native.Args);
        var written = DslWriter.FormatType(native);
        Assert.Equal(native, DslReader.ReadType(written));
    }

    [Fact]
    public void ToStringShowsBitTypes()
    {
        Assert.Equal("bit", new BitRef().ToString());
        Assert.Equal("uint(3)", new BitIntRef("3").ToString());
        Assert.Equal("int(width)", new BitIntRef("width", true).ToString());
        Assert.Equal("uint(3, excess 4)", new BitIntRef("3", false, 4).ToString());
        Assert.Equal("bitvar(3)", new BitVarRef(3).ToString());
        Assert.Equal("bitvar(3, max 20)", new BitVarRef(3, 20).ToString());
        Assert.Equal("bits(T)", new BitRegionRef(new NamedRef("T")).ToString());
        Assert.Equal("bits(T, fill 0xb4, always, check strict)", new BitRegionRef(new NamedRef("T"), 0xb4, true, PaddingCheck.Strict).ToString());
        Assert.Equal("T[total cells]", new ArrayRef(new NamedRef("T"), new LengthSpec(LengthKind.Total, Expression: "cells")).ToString());
    }

    // ------------------------------------------------------------------ references and normalizing

    [Fact]
    public void EnumsInWidthsTotalsAndWeightsAreReferences()
    {
        var node = Read("""
            struct: Node
            weight: "kind == Weights::heavy ? 2 : 1"
            fields:
              - {name: kind, type: u8}
              - {name: a, type: {uint: "Sizes::wide"}}
              - {name: r, type: {bits: {array: {uint: 2}, total: "Totals::all"}}}
            """);
        Assert.Equal(["Sizes", "Totals", "Weights"], TypeReferences.Of(node).Distinct().Order());

        var variant = Read("""
            variant: V
            tag: {uint: 1}
            cases:
              - {name: a, tag: 0, type: {bits: Inner}, weight: "Weights::heavy"}
              - {name: b, tag: 1}
            """);
        Assert.Equal(["Inner", "Weights"], TypeReferences.Of(variant).Distinct().Order());
        // The region's content counts as a reference too.
        Assert.Equal(["T"], TypeReferences.Of(new BitRegionRef(new NamedRef("T"))));
        Assert.Equal(["T"], TypeReferences.Of(new ArrayRef(new BitRegionRef(new NamedRef("T")), LengthSpec.Default)));
    }

    [Fact]
    public void ProjectsNormalizeTheContentOfARegion()
    {
        var project = FormatProject.InMemory([], natives: Minecraft.MinecraftLibrary.NativeSet);
        var region = Assert.IsType<BitRegionRef>(project.Normalize(new BitRegionRef(new NamedRef("nbt"), 0xb4, true)));
        Assert.Equal(new NativeRef("nbt"), region.Inner);
        Assert.Equal((byte)0xb4, region.Fill);
        Assert.True(region.Always);

        var definition = Assert.IsType<StructDef>(DslReader.Read("struct: S\nfields:\n  - {name: r, type: {bits: nbt}}\n  - {name: items, type: {array: {bits: nbt}, total: 4}}\n", "t.yaml", [])!);
        project = FormatProject.InMemory([definition], natives: Minecraft.MinecraftLibrary.NativeSet);
        Assert.Equal(new NativeRef("nbt"), ((BitRegionRef)definition.Fields[0].Type).Inner);
        Assert.Equal(new NativeRef("nbt"), ((BitRegionRef)((ArrayRef)definition.Fields[1].Type).Element).Inner);
        Assert.NotNull(project.Find("S"));
    }

    // ------------------------------------------------------------------ the validator

    [Fact]
    public void AReservedNameIsAnError()
    {
        Assert.Contains(Errors("struct: bit\nfields:\n  - a: u8\n"), e => e.Contains("'bit' is a reserved name", StringComparison.Ordinal));
        Assert.Contains(Errors("alias: bit\ntype: u8\n"), e => e.Contains("'bit' is a reserved name", StringComparison.Ordinal));
        Assert.Contains(Errors("enum: bit\nvalues: {a: 0}\n"), e => e.Contains("'bit' is a reserved name", StringComparison.Ordinal));
        Assert.Empty(Errors("struct: bits\nfields:\n  - a: u8\n"));
        Assert.Empty(Errors("struct: Bit\nfields:\n  - a: u8\n"));
    }

    [Fact]
    public void ValidBitDefinitionsHaveNoErrors()
    {
        Assert.Empty(Errors(
            RleNode,
            "struct: RleRuns\nparams: {cells: u32, width: u8}\nfields:\n  - {name: nodes, type: {array: \"RleNode(width)\", total: cells}}\n",
            "struct: Block\nfields:\n  - {name: bits, type: u8}\n  - {name: runs, type: {bits: \"RleRuns(4096, bits)\", fill: 0xb4, always: true, check: strict}}\n"));
        Assert.Empty(Errors(
            "variant: LightNode\ntag: {uint: 2}\ncases:\n  - {name: a, tag: 0, type: LightRun, weight: count}\n  - {name: b, tag: 3, weight: 1}\n  - {name: c, tag: 1, type: bit, weight: value}\n",
            "struct: LightRun\nfields:\n  - {name: value, type: {uint: 4}}\n  - {name: count, type: {bitvar: 3}, min: 1}\n",
            "alias: LightData\ntype: {bits: {array: LightNode, total: 4096}, fill: 0xb4, always: true, check: strict}\n"));
        Assert.Empty(Errors(
            "struct: Heights\nparams: {maxBits: u8}\nfields:\n  - {name: step, type: {uint: 3, excess: 4}}\n  - {name: v, type: {uint: maxBits}}\n  - {name: n, type: {int: \"maxBits + 1\"}}\n  - {name: flags, type: \"bit[8]\"}\n"));
        Assert.Empty(Errors(
            "struct: TextureRun\nweight: count\nfields:\n  - low: u8\n  - {name: count, type: u32, computed: \"low + 1\", virtual: true}\n  - {name: values, type: {array: u16, length: count}}\n"));
    }

    [Theory]
    [InlineData("{uint: 65}", "uint 65 is not in 0 to 64 bits")]
    [InlineData("{uint: -1}", "uint -1 is not in 0 to 64 bits")]
    [InlineData("{int: 0}", "int 0 is not in 1 to 64 bits")]
    [InlineData("{int: 65}", "int 65 is not in 1 to 64 bits")]
    [InlineData("{bitvar: 0}", "bitvar 0 is not in 1 to 7 bits per group")]
    [InlineData("{bitvar: 8}", "bitvar 8 is not in 1 to 7 bits per group")]
    [InlineData("{bitvar: 3, max: 65}", "The max of bitvar is 65, which is not in 1 to 64")]
    [InlineData("{bitvar: 3, max: 0}", "The max of bitvar is 0, which is not in 1 to 64")]
    [InlineData("{uint: later}", "The width expression uses 'later', which is not an earlier field")]
    [InlineData("{uint: nothing}", "The width expression uses 'nothing', which is not an earlier field")]
    [InlineData("{uint: \"self + 1\"}", "The width expression uses 'self', which is not an earlier field")]
    [InlineData("{uint: \"bitlen(\"}", "Invalid width expression")]
    [InlineData("{uint: \"Nope::x\"}", "Unknown enum constant Nope::x")]
    [InlineData("{array: bit, total: 4}", null)]
    [InlineData("{array: u8, total: -1}", "The total of an array can't be negative")]
    [InlineData("{array: u8, total: later}", "The total expression uses 'later', which is not an earlier field")]
    public void BitTypesAreChecked(string type, string? message)
    {
        var errors = Errors($"struct: T\nfields:\n  - n: u8\n  - {{name: self, type: {type}}}\n  - later: u8\n");
        if (message == null) Assert.DoesNotContain(errors, e => e.Contains("width", StringComparison.Ordinal) || e.Contains("total", StringComparison.Ordinal));
        else Assert.Contains(errors, e => e.Contains(message, StringComparison.Ordinal));
    }

    [Fact]
    public void WidthsCanUseParametersAndEarlierFieldsAlsoInElements()
    {
        Assert.Empty(Errors("struct: T\nparams: {w: u8}\nfields:\n  - n: u8\n  - {name: a, type: {bits: {array: {uint: w}, length: n}}}\n  - {name: b, type: {bits: {array: {int: n}, total: w}}}\n  - {name: c, type: {bits: {uint: \"n + w\"}}}\n"));
        var errors = Errors("struct: T\nfields:\n  - {name: a, type: {bits: {array: {uint: n}, length: 2}}}\n  - n: u8\n");
        Assert.Contains(errors, e => e.Contains("uses 'n', which is not an earlier field", StringComparison.Ordinal));
    }

    [Fact]
    public void WidthsAndTotalsNeedAStruct()
    {
        Assert.Contains(Errors("alias: A\ntype: {uint: n}\n"), e => e.Contains("Width expression 'n' can only be used in a struct field", StringComparison.Ordinal));
        Assert.Contains(Errors("alias: A\ntype: {array: u8, total: n}\n"), e => e.Contains("Total expression 'n' can only be used in a struct field", StringComparison.Ordinal));
        Assert.Empty(Errors("alias: A\ntype: {bits: {array: {uint: 4}, total: 16}}\n"));
    }

    [Fact]
    public void SignedAndExcessDontGoTogether()
    {
        Assert.Throws<FormatDefinitionException>(() => DslReader.ReadType("{int: 3, excess: 4}"));
        var project = FormatProject.InMemory([new StructDef
        {
            Name = "T", Fields = { new FieldDef { Name = "a", Type = new BitIntRef("3", true, 4) } },
        }]);
        Validation.Validator.Validate(project);
        Assert.Contains(project.Diagnostics, d => d.Severity == Severity.Error && d.Message.Contains("'excess' can't be used together", StringComparison.Ordinal));
    }

    [Fact]
    public void TotalOnlyAppliesToArrays()
    {
        var project = FormatProject.InMemory([new StructDef
        {
            Name = "T",
            Fields =
            {
                new FieldDef { Name = "a", Type = new StringRef(null, new LengthSpec(LengthKind.Total, Expression: "4")) },
                new FieldDef { Name = "b", Type = new BytesRef(new LengthSpec(LengthKind.Total, Expression: "4")) },
                new FieldDef { Name = "c", Type = new ArrayRef(new PrimitiveRef(PrimitiveKind.U8), new LengthSpec(LengthKind.Total, Expression: "")) },
            },
        }]);
        Validation.Validator.Validate(project);
        var errors = project.Diagnostics.Where(d => d.Severity == Severity.Error).Select(d => d.Message).ToList();
        Assert.Equal(2, errors.Count(e => e.Contains("'total' only applies to arrays", StringComparison.Ordinal)));
        Assert.Contains(errors, e => e.Contains("'total' needs a number or an expression", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("count + p", "which is a parameter; a weight can only use the fields of the element")]
    [InlineData("count + other", "The weight expression uses 'other', which is not a field")]
    [InlineData("len(count)", null)]
    [InlineData("sizeof(count)", "can only be used in the expression of a computed field")]
    [InlineData("count +", "Invalid weight expression")]
    [InlineData("Nope::x", "Unknown enum constant Nope::x")]
    [InlineData("count * 2 + (flag ? 1 : 0)", null)]
    public void WeightsUseTheFieldsOfTheElement(string weight, string? message)
    {
        var errors = Errors($"struct: T\nparams: {{p: u8}}\nweight: \"{weight}\"\nfields:\n  - count: u8\n  - flag: bool\n");
        if (message == null) Assert.DoesNotContain(errors, e => e.Contains("weight", StringComparison.Ordinal) || e.Contains("len", StringComparison.Ordinal));
        else Assert.Contains(errors, e => e.Contains(message, StringComparison.Ordinal));
    }

    [Fact]
    public void CaseWeightsUseThePayload()
    {
        Assert.Contains(Errors("struct: P\nparams: {p: u8}\nfields:\n  - n: u8\n", "variant: V\ntag: u8\ncases:\n  - {name: a, tag: 0, type: \"P(1)\", weight: p}\n"),
            e => e.Contains("which is a parameter", StringComparison.Ordinal));
        Assert.Contains(Errors("variant: V\ntag: u8\ncases:\n  - {name: a, tag: 0, type: u8, weight: n}\n"),
            e => e.Contains("The weight expression uses 'n', which is not a field", StringComparison.Ordinal));
        Assert.Contains(Errors("variant: V\ntag: u8\ncases:\n  - {name: a, tag: 0, weight: value}\n"),
            e => e.Contains("The weight expression uses 'value', which is not a field", StringComparison.Ordinal));
        Assert.Empty(Errors("variant: V\ntag: u8\ncases:\n  - {name: a, tag: 0, type: u8, weight: value}\n  - {name: b, tag: 1, weight: 3}\n"));
    }

    [Fact]
    public void VirtualNeedsComputedInTheValidatorToo()
    {
        var project = FormatProject.InMemory([new StructDef
        {
            Name = "T", Fields = { new FieldDef { Name = "a", Type = new PrimitiveRef(PrimitiveKind.U8), Virtual = true } },
        }]);
        Validation.Validator.Validate(project);
        Assert.Contains(project.Diagnostics, d => d.Severity == Severity.Error && d.Message.Contains("virtual needs a computed field", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("4", "Tag 4 of case a doesn't fit uint 2")]
    [InlineData("-1", "Tag -1 of case a doesn't fit uint 2")]
    [InlineData("3", null)]
    [InlineData("0", null)]
    public void BitTagsMustFitTheirWidth(string tag, string? message)
    {
        var errors = Errors($"variant: V\ntag: {{uint: 2}}\ncases:\n  - {{name: a, tag: {tag}}}\n");
        if (message == null) Assert.Empty(errors);
        else Assert.Contains(errors, e => e.Contains(message, StringComparison.Ordinal));
    }

    [Fact]
    public void BitTagsNeedConstantUnsignedWidths()
    {
        foreach (var tag in new BitIntRef[] { new("width"), new("2", true), new("2", false, 1), new("0"), new("65") })
        {
            var variant = new VariantDef { Name = "V", Tag = tag };
            variant.Cases.Add(new VariantCase { Name = "a", TagValue = 0 });
            var project = FormatProject.InMemory([variant]);
            Validation.Validator.Validate(project);
            Assert.Contains(project.Diagnostics, d => d.Severity == Severity.Error && d.Message.Contains("a bit tag is {uint: n}", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void ParametersCantBeBitTypes()
    {
        Assert.Contains(Errors("struct: T\nparams: {a: bit}\nfields:\n  - b: u8\n"), e => e.Contains("a parameter is a bool, an integer or an enum", StringComparison.Ordinal));
        Assert.Contains(Errors("struct: T\nparams: {a: {uint: 3}}\nfields:\n  - b: u8\n"), e => e.Contains("a parameter is a bool, an integer or an enum", StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------ generators and plain types

    private static FormatProject BitProject() => FormatProject.InMemory(
    [
        DslReader.Read("struct: Flags\nfields:\n  - {name: r, type: {bits: {array: bit, length: 8}, fill: 0xb4, always: true}}\n", "t.yaml", [])!,
        DslReader.Read("alias: Region\ntype: {bits: {uint: 4}}\n", "t.yaml", [])!,
        DslReader.Read("struct: ViaAlias\nfields:\n  - r: Region\n", "t.yaml", [])!,
        DslReader.Read("struct: Weighed\nweight: 1\nfields:\n  - a: u8\n", "t.yaml", [])!,
        DslReader.Read("struct: Virt\nfields:\n  - a: u8\n  - {name: b, type: u8, computed: a, virtual: true}\n", "t.yaml", [])!,
        DslReader.Read("struct: Totals\nfields:\n  - {name: t, type: {array: Weighed, total: 3}}\n", "t.yaml", [])!,
        DslReader.Read("variant: Tagged\ntag: {uint: 1}\ncases:\n  - {name: a, tag: 0}\n  - {name: b, tag: 1, weight: 1}\n", "t.yaml", [])!,
        DslReader.Read("struct: Plain\nfields:\n  - a: u8\n", "t.yaml", [])!,
    ]);

    [Fact]
    public void TheSimulatorStillHandlesPlainTypesInAProjectWithBits()
    {
        var codec = new Codec(BitProject());
        var encoded = codec.Encode("Plain", JsonNode.Parse("{\"a\": 7}"));
        Assert.True(encoded.Success, string.Join("\n", encoded.Diagnostics));
        Assert.Equal([7], encoded.Bytes);
        Assert.Equal(7L, (long)codec.Decode("Plain", [7]).Value!["a"]!);
        // A weight on its own changes nothing on the wire.
        Assert.True(codec.Encode("Weighed", JsonNode.Parse("{\"a\": 7}")).Success);
    }

    private static CodegenTarget BitTarget(string generator) => new()
    {
        Name = generator,
        Generator = generator,
        Output = "generated",
        Options = generator switch
        {
            "java-stream" => new JsonObject { ["package"] = "generated.test" },
            "c" => new JsonObject(),
            _ => new JsonObject { ["namespace"] = "Generated.Test" },
        },
    };

    [Theory]
    [InlineData("csharp")]
    [InlineData("csharp-stream")]
    public void TheCSharpGeneratorsGenerateEveryDefinitionWhichUsesBits(string generator)
    {
        var output = CodeGeneration.Generate(BitProject(), BitTarget(generator));
        Assert.DoesNotContain(output.Diagnostics, d => d.Severity == Severity.Error);
        foreach (var name in new[] { "Flags", "Weighed", "Virt", "Totals", "Tagged", "Plain" })
            Assert.Contains(output.Files, f => f.Path.EndsWith($"{name}.g.cs", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("c")]
    public void GeneratorsWithoutBitStreamsReportOnlyTheDefinitionsWhichUseThem(string generator)
    {
        var output = CodeGeneration.Generate(BitProject(), BitTarget(generator));
        var errors = output.Diagnostics.Where(d => d.Severity == Severity.Error).Select(d => d.Message).ToList();
        foreach (var name in new[] { "Flags", "Weighed", "Virt", "Totals", "Tagged", "ViaAlias" })
            Assert.Contains(errors, e => e.StartsWith(name + ":", StringComparison.Ordinal) && e.Contains($"is not supported by the {generator} generator yet", StringComparison.Ordinal));
        Assert.DoesNotContain(errors, e => e.StartsWith("Plain:", StringComparison.Ordinal));
        Assert.Contains(output.Files, f => f.Content.Contains("Plain", StringComparison.Ordinal));
        // Every failure is the explicit one, none is a generator that doesn't know the type.
        Assert.DoesNotContain(errors, e => e.Contains("Unsupported type", StringComparison.Ordinal));
        Assert.Equal(6, errors.Count);
    }

    [Theory]
    [InlineData("java-memory")]
    [InlineData("glsl")]
    public void MemoryLayoutsRejectBitConstructs(string generator)
    {
        var output = CodeGeneration.Generate(BitProject(), new CodegenTarget { Name = generator, Generator = generator, Output = "generated", Options = new JsonObject { ["package"] = "generated.memory" } });
        var errors = output.Diagnostics.Where(d => d.Severity == Severity.Error).Select(d => d.Message).ToList();
        Assert.Contains(errors, e => e.StartsWith("Flags:", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("Totals:", StringComparison.Ordinal));
        Assert.DoesNotContain(errors, e => e.StartsWith("Plain:", StringComparison.Ordinal));
    }

    [Fact]
    public void JavaStreamGeneratesEveryBitConstruct()
    {
        var output = CodeGeneration.Generate(BitProject(), BitTarget("java-stream"));
        Assert.DoesNotContain(output.Diagnostics, d => d.Severity == Severity.Error);
        foreach (var name in new[] { "Flags", "Weighed", "Virt", "Totals", "Tagged", "ViaAlias", "Plain" })
            Assert.Contains(output.Files, f => f.Path.EndsWith("/" + name + ".java", StringComparison.Ordinal));
    }

    [Fact]
    public void ViewsOfBitTypesDontThrow()
    {
        // The editor shows types with ToString and the mapping form; neither may throw on any new type.
        TypeRef[] types =
        [
            new BitRef(), new BitIntRef("3"), new BitIntRef("w", true), new BitIntRef("3", false, 4), new BitVarRef(3), new BitVarRef(3, 10),
            new BitRegionRef(new BitRef()), new BitRegionRef(new NamedRef("T"), 0xb4, true, PaddingCheck.Strict),
            new ArrayRef(new NamedRef("T"), new LengthSpec(LengthKind.Total, Expression: "n")),
        ];
        foreach (var type in types)
        {
            Assert.NotEmpty(type.ToString());
            Assert.Equal(type, DslReader.ReadType(DslWriter.FormatType(type)));
        }
    }
}
