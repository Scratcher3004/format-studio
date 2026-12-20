using System.Globalization;
using FormatStudio.Codegen.Docs;
using FormatStudio.Dsl;
using FormatStudio.Layout;
using FormatStudio.Minecraft;
using FormatStudio.Model;
using FormatStudio.Projects;
using FormatStudio.Simulation;
using static FormatStudio.Tests.Layout.LayoutKit;

namespace FormatStudio.Tests.Docs;

/// <summary>The details of the layout tables that the golden texts of the fixture don't show: number bases, sentences, escaping, culture, invalid input.</summary>
public class LayoutMarkdownEdgeTests
{
    private static string Render(FormatProject project, string name, LayoutOptions? options = null) =>
        new LayoutMarkdown(project).Render(project.Find(name)!, options ?? new LayoutOptions(), NoLinks.Instance);

    private static string[] Lines(string text) => text.Split('\n');

    /// <summary>A project whose numbers take the given byte order and whose default length prefix is a <c>u16</c>.</summary>
    private static FormatProject WithU16Lengths(Endian endian, params string[] definitions)
    {
        var settings = new ProjectSettings { Defaults = { Endian = endian, Length = new PrimitiveRef(PrimitiveKind.U16) } };
        var diagnostics = new DiagnosticBag();
        var types = definitions.Select((text, index) => DslReader.Read(text, $"types/Definition{index}.yaml", diagnostics)!).ToList();
        Assert.False(diagnostics.Any(d => d.Severity != Severity.Info), string.Join("\n", diagnostics));
        return FormatProject.InMemory(types, settings);
    }

    // ------------------------------------------------------------------ number bases

    [Fact]
    public void EnumValuesAreShownInTheBaseTheyAreWrittenIn() => Assert.Equal("""
        <a id="fs-Mask"></a>Enum on `u8` (1 byte). Other values are not allowed.

        | Value | Name | Notes |
        |---:|---|---|
        | 0xf | `low` |  |
        | 0xf0 | `high` | The upper half. |
        | 3 | `plain` |  |
        | 0x10 | `long` |  |
        """, Render(Project("""
            enum: Mask
            type: u8
            values:
              low: 0x0f
              high: {value: 0xf0, doc: The upper half.}
              plain: 3
              long: {value: 0x10}
            """), "Mask"));

    [Fact]
    public void AnEnumThatKeepsUnknownValuesSaysSoAndOneThatDoesNotSaysTheyAreNotAllowed()
    {
        var project = Project(
            "enum: Open\ntype: u8\nallowUnknown: true\nvalues: {a: 0}\n",
            "enum: Closed\ntype: u8\nvalues: {a: 0}\n");
        Assert.Contains("Values that are not listed are kept.", Render(project, "Open"));
        Assert.DoesNotContain("not allowed", Render(project, "Open"));
        Assert.Contains("Other values are not allowed.", Render(project, "Closed"));
        Assert.DoesNotContain("kept", Render(project, "Closed"));
        Assert.DoesNotContain("rejected", Render(project, "Closed"));
    }

    [Fact]
    public void AFlagsEnumIsOpenInEveryGeneratorSoItNeverSaysThatOtherValuesAreNotAllowed()
    {
        var project = Project(
            "enum: Bits\ntype: u8\nflags: true\nvalues: {a: 1, b: 2}\n",
            "enum: OpenBits\ntype: u8\nflags: true\nallowUnknown: true\nvalues: {a: 1, b: 2}\n",
            "enum: WideBits\ntype: varuint32\nflags: true\nvalues: {a: 1, b: 2}\n");
        Assert.Contains("Enum on `u8` (1 byte). Flags: values are combined with bitwise or.\n", Render(project, "Bits"));
        Assert.DoesNotContain("allowed", Render(project, "Bits"));
        Assert.DoesNotContain("rejected", Render(project, "Bits"));
        Assert.Contains("Flags: values are combined with bitwise or. Values that are not listed are kept.", Render(project, "OpenBits"));
        Assert.DoesNotContain("allowed", Render(project, "WideBits"));
    }

    [Fact]
    public void ConstantsAreShownInTheBaseTheyAreWrittenIn()
    {
        var project = Project("""
            struct: S
            fields:
              - {name: magic, type: i32, const: 0x4d43434a}
              - {name: version, type: u8, const: 3}
              - {name: bits, type: u8, const: 0b101}
              - {name: name, type: {string: ascii, length: 4}, const: "ab"}
            """);
        var rows = Lines(Render(project, "S"));
        Assert.Contains("Always `0x4d43434a`.", rows[4]);
        Assert.Contains("Always `3`.", rows[5]);
        Assert.Contains("Always `0b101`.", rows[6]);
        Assert.Contains("Always `\"ab\"`.", rows[7]);
    }

    [Fact]
    public void TheConditionComesBeforeTheConstantInTheNotes()
    {
        var project = Project("""
            struct: S
            fields:
              - {name: kind, type: u8}
              - {name: magic, type: u8, const: 0x2a, if: "kind == 1", doc: The marker.}
            """);
        Assert.Contains("| The marker. Only present if `kind == 1`. Always `0x2a`. |", Render(project, "S"));
    }

    [Fact]
    public void RangesAreShownInTheBaseTheyAreWrittenIn()
    {
        var project = Project("struct: S\nfields:\n  - {name: a, type: u8, min: 0x10, max: 0xff}\n  - {name: b, type: f32, min: 0.25, max: 1.5}\n");
        var text = Render(project, "S");
        Assert.Contains("Range: 0x10 to 0xff.", text);
        Assert.Contains("Range: 0.25 to 1.5.", text);
    }

    [Fact]
    public void VariantTagsAreShownInTheBaseTheyAreWrittenIn()
    {
        var project = Project("variant: V\ntag: u8\ncases:\n  - {name: a, tag: 0x10, type: u8}\n  - {name: b, tag: 32}\n  - {name: c, tag: 0b1000000}\n");
        var table = Render(project, "V");
        Assert.Contains("| `0x10` | `a` |", table);
        Assert.Contains("| `32` | `b` |", table);
        Assert.Contains("| `0b1000000` | `c` |", table);
    }

    // ------------------------------------------------------------------ names and anchors

    [Fact]
    public void ALibraryDefinitionHasAnAnchorWithoutDots()
    {
        var directory = TestPaths.NewTempDirectory();
        File.WriteAllText(Path.Combine(directory, "p.fstudio.yaml"), "name: p\ndependencies: [minecraft]\nsources: [types/*.yaml]\n");
        Directory.CreateDirectory(Path.Combine(directory, "types"));
        File.WriteAllText(Path.Combine(directory, "types", "A.yaml"), "struct: A\nfields:\n  - {name: pos, type: minecraft.BlockPos}\n");
        var project = FormatProject.Load(directory);
        var library = project.Modules[MinecraftLibrary.Name].Types.Values.First(d => d.Name == "BlockPos");
        Assert.Equal("minecraft.BlockPos", library.QualifiedName);
        Assert.Equal("fs-minecraft-BlockPos", DocAnchors.Id(library));
        Assert.Equal("<a id=\"fs-minecraft-BlockPos\"></a>", DocAnchors.Element(library));
        Assert.StartsWith("<a id=\"fs-minecraft-BlockPos\"></a>Bit field on", new LayoutMarkdown(project).Render(library, new LayoutOptions(), NoLinks.Instance));
        Assert.Equal("fs-A", DocAnchors.Id(project.Find("A")!));
    }

    [Fact]
    public void ATitleIsNeverReadAsHtml()
    {
        var project = Project("struct: S\ntitle: \"Use <b>x</b> & `<y>`\"\nfields:\n  - {name: a, type: u8}\n");
        var text = Render(project, "S", new LayoutOptions { Block = LayoutBlock.Entry, Names = NameStyle.Title });
        Assert.StartsWith("### Use &lt;b&gt;x&lt;/b&gt; & `<y>`<a id=\"fs-S\"></a>\n", text);
    }

    [Fact]
    public void AStringTagWithAQuoteOrBackslashIsEscapedInItsQuotes()
    {
        var project = Project("variant: V\ntag: string\ncases:\n  - {name: a, tag: 'q\"uote|x', type: u8}\n  - {name: b, tag: 'back\\slash'}\n");
        var table = Render(project, "V");
        Assert.Contains("| `\"q\\\"uote\\|x\"` | `a` |", table);
        Assert.Contains("| `\"back\\\\slash\"` | `b` |", table);
    }

    [Fact]
    public void QuotedTextEscapesTheQuoteAndTheBackslash()
    {
        Assert.Equal("\"ab\"", DocText.Quoted("ab"));
        Assert.Equal("\"a\\\"b\\\\c\"", DocText.Quoted("a\"b\\c"));
    }

    // ------------------------------------------------------------------ byte order

    [Theory]
    [InlineData("string", true)]
    [InlineData("{string: ascii, length: u16}", true)]
    [InlineData("{string: ascii, length: u8}", false)]
    [InlineData("{string: ascii, length: varint32}", false)]
    [InlineData("{string: ascii, length: u16be}", false)]
    [InlineData("{string: ascii, length: 4}", false)]
    [InlineData("bytes", true)]
    [InlineData("\"bytes[u8]\"", false)]
    [InlineData("\"u8[u16]\"", true)]
    [InlineData("\"u8[u8]\"", false)]
    [InlineData("\"u8[4]\"", false)]
    [InlineData("\"u16le[4]\"", false)]
    [InlineData("{sized: u16, length: 6, fill: zero}", true)]
    [InlineData("{sized: u8, length: 6, fill: zero}", false)]
    [InlineData("{sized: u8, length: u16}", true)]
    [InlineData("{sized: u8, length: n}", false)]
    [InlineData("{map: {key: u8, value: u8}}", true)]
    [InlineData("{map: {key: u8, value: u8}, length: u8}", false)]
    [InlineData("{map: {key: u8, value: u16}, length: u8}", true)]
    [InlineData("{map: {key: u32, value: u8}, length: 2}", true)]
    [InlineData("{map: {key: u8, value: u8}, length: 2}", false)]
    [InlineData("\"u16?\"", true)]
    [InlineData("\"u8?\"", false)]
    public void TheByteOrderIsSaidWhenAnyNumberOfTheTypeTakesTheDefault(string type, bool said)
    {
        var project = WithU16Lengths(Endian.Little, $"struct: T\nfields:\n  - {{name: n, type: u8}}\n  - {{name: f, type: {type}}}\n");
        var text = Render(project, "T");
        Assert.True(said == text.Contains("Byte order: little endian."), text);
    }

    [Fact]
    public void AProjectWithBigEndianSaysBig()
    {
        var project = WithU16Lengths(Endian.Big, "struct: T\nfields:\n  - {name: f, type: string}\n");
        Assert.Contains("Size: 2 or more bytes. Byte order: big endian.", Render(project, "T"));
    }

    // ------------------------------------------------------------------ notes of the parts of arrays and maps

    [Fact]
    public void TheNotesOfAnArrayElementAreThoseOfTheElementType()
    {
        var project = Project("""
            struct: T
            fields:
              - {name: regions, type: {array: {sized: u16, length: 4, fill: zero, check: strict}, length: 3}}
              - {name: streams, type: {array: {bits: {uint: 4}, always: true, check: warn}, length: 2}}
              - {name: maybe, type: "u8?[2]"}
              - {name: nested, type: {array: "u8?", length: 2}}
              - {name: lookup, type: {map: {key: {sized: u8, length: 2, fill: 0xff, check: ignore}, value: "u8?"}, length: 2}}
              - {name: text, type: {array: {string: ascii, length: 3, pad: "x"}, length: 2}}
            """);
        var rows = Lines(Render(project, "T"));
        Assert.Contains("The rest of the region is filled with zero bytes. Other bytes are an error.", rows[4]);
        Assert.Contains("Bit stream, most significant bit first. The last byte is padded with the leading bits of `0x00`.", rows[5]);
        Assert.Contains("A stream that ends on a byte boundary is followed by a whole padding byte. Other padding is a warning.", rows[5]);
        Assert.Contains("A presence byte (`bool`) comes first.", rows[6]);
        Assert.Contains("A presence byte (`bool`) comes first.", rows[7]);
        Assert.Contains("The rest of the region is filled with `0xff`. Other bytes are ignored. A presence byte (`bool`) comes first.", rows[8]);
        Assert.Contains("Padded with `x` up to the length.", rows[9]);
    }

    [Fact]
    public void AnArrayThatEndsOnAConditionSaysSoAndSaysWhatTheElementsNeed()
    {
        var project = Project("struct: T\nfields:\n  - {name: items, type: {array: \"u8?\", until: \"it == 0\"}}\n");
        var text = Render(project, "T");
        Assert.Contains("Elements follow until one satisfies `it == 0` (it is included). A presence byte (`bool`) comes first.", text);
    }

    // ------------------------------------------------------------------ culture and line endings

    private static void UnderCulture(string name, Action action)
    {
        var current = CultureInfo.CurrentCulture;
        var ui = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = new CultureInfo(name);
            action();
        }
        finally
        {
            CultureInfo.CurrentCulture = current;
            CultureInfo.CurrentUICulture = ui;
        }
    }

    private static string RenderAll(FormatProject project, LayoutOptions options) =>
        string.Join("\n\n---\n\n", project.Types.Values.OrderBy(d => d.QualifiedName, StringComparer.Ordinal)
            .Select(d => new LayoutMarkdown(project).Render(d, options, NoLinks.Instance)));

    [Theory]
    [InlineData("de-DE")]
    [InlineData("fr-FR")]
    [InlineData("tr-TR")]
    public void TheDocumentsOfTheFixtureDoNotDependOnTheCulture(string culture)
    {
        var project = FormatProject.Load(TestPaths.Docs);
        var options = new[]
        {
            new LayoutOptions(),
            new LayoutOptions { Block = LayoutBlock.Entry, Base = NumberBase.Hex, Offsets = OffsetMode.Always, Cases = CaseMode.Expand },
        };
        foreach (var option in options)
        {
            var expected = RenderAll(project, option);
            Assert.NotEmpty(expected);
            UnderCulture(culture, () => Assert.Equal(expected, RenderAll(project, option)));
        }
    }

    [Fact]
    public void DecimalNumbersAndThousandsDoNotDependOnTheCulture()
    {
        var project = Project("struct: S\nfields:\n  - {name: a, type: f32, min: 0.25, max: 1234567.5}\n  - {name: b, type: \"u8[1234567]\"}\n");
        var expected = Render(project, "S");
        Assert.Contains("Range: 0.25 to 1234567.5.", expected);
        Assert.Contains("1234567", expected);
        UnderCulture("de-DE", () => Assert.Equal(expected, Render(project, "S")));
    }

    [Fact]
    public void DefinitionsWithCrlfAndCrInTheirDescriptionsRenderWithoutCr()
    {
        var text = "struct: S\r\ndoc: \"First paragraph.\\r\\n\\r\\nSecond \\rparagraph.  \"\r\nfields:\r\n" +
                   "  - {name: a, type: u8, doc: \"One.\\r\\nTwo.\\r\\n\\r\\nThree.\\rFour.\", title: \"T\\r\\nT\"}\r\n" +
                   "  - name: b\r\n    type: u8\r\n    doc: |\r\n      Block one.\r\n      Block two.\r\n";
        var diagnostics = new DiagnosticBag();
        var definition = DslReader.Read(text, "types/S.yaml", diagnostics)!;
        Assert.False(diagnostics.Any(d => d.Severity != Severity.Info), string.Join("\n", diagnostics));
        var project = FormatProject.InMemory([definition]);
        var markdown = Render(project, "S", new LayoutOptions { Block = LayoutBlock.Entry, Names = NameStyle.Title });
        Assert.DoesNotContain('\r', markdown);
        Assert.Contains("First paragraph.\n\nSecond\nparagraph.\n\nSize:", markdown);
        Assert.Contains("| One.<br>Two.<br><br>Three.<br>Four. |", markdown);
        Assert.Contains("| Block one.<br>Block two. |", markdown);
        Assert.DoesNotContain(" \n", markdown);
    }

    [Fact]
    public void ATitleWithLineBreaksIsOneLineInAHeading()
    {
        var project = Project("struct: S\ntitle: \"Two\\r\\nlines\"\nfields:\n  - {name: a, type: u8}\n");
        var heading = Lines(Render(project, "S", new LayoutOptions { Block = LayoutBlock.Entry, Names = NameStyle.Title }))[0];
        Assert.Equal("### Two lines<a id=\"fs-S\"></a>", heading);
    }

    // ------------------------------------------------------------------ definitions that are not valid

    [Fact]
    public void DefinitionsThatTheValidatorRejectsStillRender()
    {
        var project = Project("""
            struct: S
            fields:
              - {name: a, type: u8}
              - {name: pad, type: {align: 0}}
              - {name: back, type: {align: -4, from: a}}
              - {name: b, type: u8}
            """, """
            struct: Bits
            fields:
              - {name: zero, type: {bitvar: 0}}
              - {name: negative, type: {bitvar: -2}}
              - {name: nothing, type: {bitvar: 3, max: 0}}
              - {name: width, type: {uint: 3}}
            """);
        foreach (var definition in project.Types.Values)
        {
            foreach (var block in new[] { LayoutBlock.Table, LayoutBlock.Entry })
            {
                var text = Render(project, definition.Name, new LayoutOptions { Block = block, Offsets = OffsetMode.Always });
                Assert.DoesNotContain("9223372036854775807", text);
                Assert.DoesNotContain("-1..", text);
                Assert.DoesNotContain("4 to 0", text);
            }
        }

        Assert.Contains("Size: 2 bytes.", Render(project, "S"));
    }

    [Fact]
    public void AMinimumIsNeverShownAboveTheMaximum()
    {
        var project = Project("struct: S\nfields:\n  - {name: nothing, type: {bitvar: 3, max: 0}}\n");
        var text = Render(project, "S");
        Assert.DoesNotContain("4 to 0", text);
        Assert.StartsWith("<a id=\"fs-S\"></a>Made of bits, most significant bit first. Size: 4 bits.", text);
    }

    [Fact]
    public void ASizeThatOverflowsIsNotShownAsTheLargestNumber()
    {
        var project = Project("struct: S\nfields:\n  - {name: huge, type: \"u8[2000000000][2000000000][2000000000]\"}\n");
        var text = Render(project, "S");
        Assert.DoesNotContain("9223372036854775807", text);
        Assert.StartsWith("<a id=\"fs-S\"></a>Size: too large to count.", text);
        Assert.Contains("| huge | `huge` |", text);
    }

    [Theory]
    // The prefix can't hold the 300 bytes of 100 characters, so the content is at most 255 bytes.
    [InlineData("{string: mutf8, length: u8, max: 100}", "1", "0..255", "Number of bytes of the string. At most 255.")]
    // A prefix that holds it: the number is what the characters take.
    [InlineData("{string: mutf8, length: u16, max: 100}", "2", "0..300", "Number of bytes of the string. At most 300.")]
    // The region holds 8 bytes, one of them the prefix.
    [InlineData("{sized: {string: ascii, length: u8, max: 20}, length: 8, fill: zero}", "1", "0..7", "Number of bytes of the string. At most 7.")]
    // The limit is the smallest of the three, whichever it is.
    [InlineData("{sized: {string: ascii, length: u8, max: 3}, length: 8, fill: zero}", "1", "0..3", "Number of bytes of the string. At most 3.")]
    [InlineData("{sized: \"bytes[u8]\", length: 8, fill: zero}", "1", "0..7", "Number of bytes. At most 7.")]
    public void TheNotesOfALengthRowSayTheLimitTheSizeCellsUse(string type, string length, string content, string notes)
    {
        var project = Project($"alias: Al\ntype: {type}\n");
        var rows = new LayoutAnalyzer(project).Of((AliasDef)project.Find("Al")!).Rows;
        Assert.Equal([length, content], rows.Take(2).Select(r => r.Size.Text()));
        var text = Render(project, "Al");
        Assert.Contains($"| {length} | (length) |", text);
        Assert.Contains($" {notes} |", text);
        // The notes never promise more than the size cell of the characters (or bytes) next to them.
        var limit = int.Parse(content[(content.IndexOf("..", StringComparison.Ordinal) + 2)..]);
        Assert.DoesNotContain($"At most {limit + 1}.", text);
    }

    [Fact]
    public void ALengthWithoutAnyLimitSaysNoLimit()
    {
        var project = Project("alias: Al\ntype: {string: utf8, length: u8}\n");
        var text = Render(project, "Al");
        Assert.Contains("Number of bytes of the string. |", text);
        Assert.DoesNotContain("At most", text);
    }

    [Fact]
    public void AnAliasRegionWithBytesKnowsHowBigTheContentCanBe()
    {
        var project = Project("alias: Region\ntype: {sized: \"bytes[u8]\", length: 8, fill: zero}\n");
        var text = Render(project, "Region");
        Assert.Contains("| 0 | 1 | (length) |", text);
        Assert.Contains("| 1 | 0..7 | (content) |", text);
    }

    // ------------------------------------------------------------------ definitions that contain themselves

    [Theory]
    [InlineData("alias: A\ntype: B\n", "alias: B\ntype: \"A[2]\"\n")]
    [InlineData("alias: A\ntype: \"A?\"\n", "alias: B\ntype: u8\n")]
    [InlineData("alias: A\ntype: B\n", "alias: B\ntype: A\n")]
    [InlineData("alias: A\ntype: {map: {key: A, value: B}, length: 2}\n", "alias: B\ntype: {map: {key: B, value: A}, length: 2}\n")]
    public void AnAliasThatContainsItselfStillGivesADocument(string first, string second)
    {
        // No validator rules these out, and a document may be made while a project is being edited: nothing is thrown, the process lives.
        var project = Project(first, second, "struct: U\nfields:\n  - {name: a, type: A}\n  - {name: k, type: u8}\n");
        foreach (var name in new[] { "U", "A", "B" })
        {
            var text = Render(project, name, new LayoutOptions { Block = LayoutBlock.Entry });
            Assert.Contains(name, text);
        }

        Assert.StartsWith("<a id=\"fs-U\"></a>Size:", Render(project, "U"));
    }

    [Fact]
    public void ATypeInsideItselfGivesNoByteOrderLoop()
    {
        var project = Project("alias: Self\ntype: \"Self?\"\n", "struct: Y\nfields:\n  - {name: f, type: Self}\n  - {name: g, type: u16}\n");
        Assert.Contains("Byte order: big endian.", Render(project, "Y"));
    }

    [Fact]
    public void AVariantAndAnAliasSayTheByteOrderWhenAPartTakesTheProjectDefault()
    {
        var project = Project(
            "variant: VarNum\ntag: u8\ncases:\n  - {name: a, tag: 0, type: u16}\n  - {name: b, tag: 1}\n",
            "variant: VarEnumTag\ntag: Kind\ncases:\n  - {name: a, tag: x}\n",
            "enum: Kind\ntype: u16\nvalues: {x: 0}\n",
            "variant: VarByte\ntag: u8\ncases:\n  - {name: a, tag: 0, type: u8}\n  - {name: b, tag: 1, type: u16le}\n",
            "alias: BlockAddress\ntype: u40\n",
            "alias: Small\ntype: u8\n",
            "alias: Names\ntype: \"u8[3]\"\n",
            "alias: Wide\ntype: \"u16[3]\"\n");
        Assert.Contains("Size: 1 to 3 bytes. Byte order: big endian.", Render(project, "VarNum"));
        Assert.Contains("Byte order: big endian.", Render(project, "VarEnumTag"));
        Assert.DoesNotContain("Byte order", Render(project, "VarByte"));
        Assert.Contains("Alias of `u40`. Size: 5 bytes. Byte order: big endian.", Render(project, "BlockAddress"));
        Assert.DoesNotContain("Byte order", Render(project, "Small"));
        Assert.DoesNotContain("Byte order", Render(project, "Names"));
        Assert.Contains("Byte order: big endian.", Render(project, "Wide"));
    }

    [Fact]
    public void ABitRegionSaysWhatItsContentNeeds()
    {
        var project = Project(
            "struct: BitNode\nweight: \"1\"\nfields:\n  - {name: a, type: {uint: 4}}\n",
            "struct: Holder\nfields:\n  - {name: nodes, type: {bits: {array: BitNode, total: 16}}}\n  - {name: stops, type: {bits: {array: BitNode, until: \"a == 0\"}}}\n",
            "alias: Light\ntype: {bits: {array: BitNode, total: 4096}, fill: 0xb4, always: true, check: strict}\n");
        var rows = Lines(Render(project, "Holder"));
        Assert.Contains("Bit stream, most significant bit first.", rows[4]);
        Assert.Contains("Elements follow until their weights add up to `16`.", rows[4]);
        Assert.Contains("Elements follow until one satisfies `a == 0` (it is included).", rows[5]);
        Assert.Contains("Other padding is an error. Elements follow until their weights add up to `4096`.", Render(project, "Light"));
    }

    [Fact]
    public void AConstOfAnAliasThatContainsItselfIsShownAsText()
    {
        var project = Project("alias: A\ntype: B\n", "alias: B\ntype: A\n", "struct: U\nfields:\n  - {name: a, type: A, const: hello}\n");
        Assert.Contains("Always `\"hello\"`.", Render(project, "U"));
    }

    // ------------------------------------------------------------------ small details of the text

    [Fact]
    public void ASpacePadIsNamedAndNotLeftInvisible()
    {
        var project = Project("struct: S\nfields:\n  - {name: s, type: {string: ascii, length: 6, pad: ' ', max: 6}}\n  - {name: t, type: {string: ascii, length: 6, pad: zero}}\n  - {name: u, type: {string: ascii, length: 6, pad: '.'}}\n");
        var text = Render(project, "S");
        Assert.Contains("`string(ascii, 6, pad space, max 6)`", text);
        Assert.Contains("`string(ascii, 6, pad zero)`", text);
        Assert.Contains("`string(ascii, 6, pad .)`", text);
        Assert.Contains("Padded with spaces up to the length.", text);
        Assert.DoesNotContain("pad  ", text);
    }

    [Fact]
    public void ATabPadIsShownAsANumber()
    {
        var project = Project("struct: S\nfields:\n  - {name: s, type: {string: ascii, length: 6, pad: \"\\t\"}}\n");
        var text = Render(project, "S");
        Assert.Contains("`string(ascii, 6, pad 0x09)`", text);
        Assert.Contains("Padded with `0x09` up to the length.", text);
    }

    [Theory]
    [InlineData("Magic number", "Magic number. Always `0xcafebabe`.")]
    [InlineData("Magic number.", "Magic number. Always `0xcafebabe`.")]
    [InlineData("Is it magic?", "Is it magic? Always `0xcafebabe`.")]
    [InlineData("Careful!", "Careful! Always `0xcafebabe`.")]
    [InlineData("Magic:", "Magic: Always `0xcafebabe`.")]
    [InlineData("Uses `ticks`", "Uses `ticks`. Always `0xcafebabe`.")]
    public void ADescriptionWithoutAFullStopDoesNotRunIntoTheNextSentence(string doc, string expected)
    {
        var project = Project($"struct: S\nfields:\n  - {{name: a, type: i32, const: 0xcafebabe, doc: \"{doc}\"}}\n");
        Assert.Contains($"| {expected} |", Render(project, "S"));
    }

    [Theory]
    // An odd run of backslashes at the end would escape the full stop that is added: the last backslash gets one of its own.
    // The description has one backslash (two in the YAML text), the cell two.
    [InlineData("ends with backslash \\\\", "| ends with backslash \\\\. At most 5 characters. |")]
    // Three in the description, four in the cell.
    [InlineData("three \\\\\\\\\\\\", "| three \\\\\\\\. At most 5 characters. |")]
    // An even run is escaped already.
    [InlineData("two \\\\\\\\", "| two \\\\. At most 5 characters. |")]
    // A backslash that is not at the end stays as it is.
    [InlineData("in the \\\\ middle", "| in the \\ middle. At most 5 characters. |")]
    public void ABackslashAtTheEndOfADescriptionIsNotSwallowedByTheFullStopAfterIt(string doc, string expected)
    {
        var project = Project($"struct: S\nfields:\n  - {{name: a, type: {{string: utf8, max: 5}}, doc: \"{doc}\"}}\n");
        Assert.Contains(expected, Render(project, "S"));
    }

    [Fact]
    public void ADescriptionAloneIsNotChanged()
    {
        var project = Project("struct: S\nfields:\n  - {name: a, type: i32, doc: Magic number}\n  - {name: b, type: i32, doc: No full stop, if: \"a == 1\"}\n");
        var text = Render(project, "S");
        Assert.Contains("| Magic number |", text);
        Assert.Contains("| No full stop. Only present if `a == 1`. |", text);
    }

    [Fact]
    public void ThePlaceOffsetsAreCountedFromIsSaid()
    {
        var project = Project("struct: S\nfields:\n  - {name: a, type: u8}\n  - {name: b, type: u8}\n", "struct: T\nfields:\n  - {name: a, type: varint32}\n  - {name: b, type: varint32}\n");
        Assert.Contains("Offsets are counted from the start of the structure.", Render(project, "S"));
        // With fewer than two offsets, or no offsets at all, there is no column and so nothing to say about it.
        Assert.DoesNotContain("counted from", Render(project, "T"));
        Assert.DoesNotContain("counted from", Render(project, "S", new LayoutOptions { Offsets = OffsetMode.None }));
        Assert.Contains("counted from", Render(project, "T", new LayoutOptions { Offsets = OffsetMode.Relative }));
        Assert.Contains("counted from", Render(project, "T", new LayoutOptions { Columns = [LayoutColumn.Offset, LayoutColumn.Name] }));
    }

    [Fact]
    public void TheSentenceAboutOffsetsIsBeforeTheParametersAndTheTable()
    {
        var project = Project("struct: P\nparams: {n: u8}\nfields:\n  - {name: a, type: u8}\n  - {name: b, type: u8}\n");
        Assert.Equal("""
            <a id="fs-P"></a>Size: 2 bytes. Offsets are counted from the start of the structure.

            Parameters: `n` (`u8`).

            | Offset | Size | Name | Type | Notes |
            |---:|---:|---|---|---|
            | 0 | 1 | `a` | `u8` |  |
            | 1 | 1 | `b` | `u8` |  |
            """, Render(project, "P"));
    }

    [Fact]
    public void AnAliasTableSaysWhereItsOffsetsStart()
    {
        var project = Project("alias: Fixed7\ntype: {sized: {string: ascii, length: u8, max: 7}, length: 8, fill: zero}\n");
        Assert.Contains("Offsets are counted from the start of the value.", Render(project, "Fixed7"));
    }

    // ------------------------------------------------------------------ the way a description is read

    [Fact]
    public void ABackslashAtTheEndOfALineIsALineBreakInACell()
    {
        var project = Project("struct: S\nfields:\n  - name: a\n    type: u8\n    doc: |\n      first line\\\n      second line\n");
        var text = Render(project, "S");
        Assert.Contains("| first line<br>second line |", text);
        Assert.DoesNotContain("\\<br>", text);
    }

    [Fact]
    public void AnEscapedBacktickDoesNotStartACodeSpanInACell()
    {
        var project = Project("struct: S\nfields:\n  - name: a\n    type: u8\n    doc: |\n      an escaped \\`<b>\\` is text\n");
        var text = Render(project, "S");
        Assert.Contains("| an escaped \\`&lt;b&gt;\\` is text |", text);
        Assert.DoesNotContain("<b>", text);
    }

    [Fact]
    public void AnEscapedPipeAndAnEscapedBackslashStayTheWayTheyAre()
    {
        Assert.Equal("a \\| b", MarkdownEscape.Cell("a | b"));
        Assert.Equal("a \\| b", MarkdownEscape.Cell("a \\| b"));
        Assert.Equal("path C:\\\\temp<br>next", MarkdownEscape.Cell("path C:\\\\temp\nnext"));
    }

    [Fact]
    public void ACodeFenceThatIsNotClosedInADescriptionIsClosedAtItsEnd()
    {
        var project = Project("struct: S\ndoc: |\n  Intro\n  ```\n  code that is never closed\nfields:\n  - {name: a, type: u8}\n");
        var text = Render(project, "S", new LayoutOptions { Block = LayoutBlock.Entry });
        Assert.Contains("code that is never closed\n```\n\nSize: 1 byte.", text);
    }

    [Theory]
    [InlineData("Intro\n```\ncode\n```\nafter")]
    [InlineData("Intro\n~~~\ncode\n~~~")]
    [InlineData("Intro\n````\n```\ncode\n````")]
    [InlineData("No fence at all")]
    [InlineData("A fence ``` inside a line")]
    public void ClosedFencesAndTextWithoutOnesAreLeftAlone(string doc) => Assert.Equal(doc, MarkdownEscape.Block(doc));

    [Theory]
    [InlineData("Intro\n```\ncode", "Intro\n```\ncode\n```")]
    [InlineData("~~~~\ncode\n~~~", "~~~~\ncode\n~~~\n~~~~")]
    [InlineData("Intro\n  ```text\ncode", "Intro\n  ```text\ncode\n```")]
    public void AFenceThatIsNotClosedIsClosedWithTheSameKind(string doc, string expected) => Assert.Equal(expected, MarkdownEscape.Block(doc));

    // ------------------------------------------------------------------ variants

    [Fact]
    public void AVariantWithATagOfItsOwnSaysItsUsersGiveTheirOwn()
    {
        var project = Project(
            "variant: StrTag\ntag: {string: ascii, length: u8, max: 8}\ncases:\n  - {name: a, type: u8, tag: a}\n  - {name: c, tag: c}\n",
            "struct: UseStr\nfields:\n  - {name: k, type: string}\n  - {name: body, type: {type: StrTag, tag: k}}\n");
        var text = Render(project, "StrTag");
        Assert.Contains("Used by `UseStr.body` (tag: `k`). There the field gives the tag, and the tag of the variant is not stored.", text);
        Assert.Contains("| `\"a\"` | `a` | `u8` | 1 |  |", text);
    }

    [Fact]
    public void AVariantWithoutATagOfItsOwnNeedsNoSuchSentence()
    {
        var project = Project(
            "variant: Body\ncases:\n  - {name: a, tag: 0, type: u8}\n",
            "struct: UseBody\nfields:\n  - {name: k, type: u8}\n  - {name: body, type: Body, tag: k}\n");
        var text = Render(project, "Body");
        Assert.Contains("Used by `UseBody.body` (tag: `k`).\n", text);
        Assert.DoesNotContain("There the field", text);
        Assert.Contains("| `0` | `a` | `u8` | 1 |  |", text);
    }

    // ------------------------------------------------------------------ review of the final cross-check

    [Fact]
    public void ACaseThatHoldsAStructThroughAnAliasIsExpandedLikeOneThatHoldsItDirectly()
    {
        var project = Project(
            "alias: Alias\ntype: Payload\n",
            "struct: Payload\nfields:\n  - {name: q, type: u8}\n",
            "variant: Choice\ntag: u8\ncases:\n  - {name: a, tag: 1, type: Alias}\n  - {name: b, tag: 2, type: Payload}\n");
        var text = Render(project, "Choice", new LayoutOptions { Block = LayoutBlock.Entry, Cases = CaseMode.Expand });
        Assert.Contains("#### Case `a` (tag 1)", text);
        Assert.Contains("#### Case `b` (tag 2)", text);
        Assert.Contains("Same as case `a`.", text);
        Assert.Contains("| 1 | `q` | `u8` |  |", text);
    }

    [Fact]
    public void TheDescriptionOfAProtocolIsPartOfThePagesOfItsPackets()
    {
        var project = Project("packet: Ping\nid: 1\ngroups: [play]\nfields:\n  - {name: a, type: u8}\n");
        project.Settings.Protocols.Add(new ProtocolDef { Name = "play_server", Groups = ["play"], Doc = "Packets the server sends." });
        Assert.Contains("\nProtocol `play_server`: Packets the server sends.\n", Render(project, "Ping"));
    }

    [Fact]
    public void AVariantWithItsOwnTagSaysThatTheSizesOfTheCasesLeaveTheTagOut()
    {
        var project = Project(
            "struct: Payload\nfields:\n  - {name: q, type: u8}\n",
            "variant: Own\ntag: u8\ncases:\n  - {name: a, tag: 1, type: Payload}\n",
            "variant: Outer\ncases:\n  - {name: a, tag: 1, type: Payload}\n");
        Assert.Contains("The sizes of the cases do not include the tag.", Render(project, "Own"));
        Assert.DoesNotContain("do not include the tag", Render(project, "Outer"));
    }
}
