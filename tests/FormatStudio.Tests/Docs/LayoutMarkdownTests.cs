using FormatStudio.Codegen.Docs;
using FormatStudio.Model;
using FormatStudio.Projects;
using static FormatStudio.Tests.Layout.LayoutKit;

namespace FormatStudio.Tests.Docs;

/// <summary>The layout tables as markdown: golden text for the constructs, the options, and properties that hold for every definition.</summary>
public class LayoutMarkdownTests
{
    private static readonly Lazy<FormatProject> Fixture = new(() => FormatProject.Load(TestPaths.Docs));

    private sealed class LinkAll : ILinkResolver
    {
        public string? LinkTo(TypeDef definition) => "#" + DocAnchors.Id(definition);
    }

    private static string Render(string name, LayoutOptions? options = null, ILinkResolver? links = null, FormatProject? project = null)
    {
        project ??= Fixture.Value;
        return new LayoutMarkdown(project).Render(project.Find(name)!, options ?? new LayoutOptions(), links ?? NoLinks.Instance);
    }

    // ------------------------------------------------------------------ golden text

    [Fact]
    public void AStructIsAParagraphAndATable() => Assert.Equal("""
        <a id="fs-JournalRecord"></a>Size: 36 bytes. Byte order: big endian. Offsets are counted from the start of the structure.

        | Offset | Size | Name | Type | Notes |
        |---:|---:|---|---|---|
        | 0 | 4 | `x` | `i32` | Chunk X. |
        | 4 | 4 | `z` | `i32` | Chunk Z. |
        | 8 | 8 | `oldLocation` | `i64` | Old block address; 0 is none. |
        | 16 | 4 | `oldSize` | `i32` |  |
        | 20 | 8 | `newLocation` | `i64` | New block address; 0 is none. |
        | 28 | 4 | `newSize` | `i32` |  |
        | 32 | 4 | `crc` | `i32` | CRC32 of the new data. 0 skips the check. |
        """, Render("JournalRecord"));

    [Fact]
    public void AnEntryHasAHeadingAndTheDescription() => Assert.Equal("""
        ## MainTableEntry<a id="fs-MainTableEntry"></a>

        16 bytes. The location is patched in place (bytes 8 to 15).

        Size: 16 bytes. Byte order: big endian. Offsets are counted from the start of the structure.

        | Offset | Size | Name | Type | Notes |
        |---:|---:|---|---|---|
        | 0 | 4 | `chunkX` | `i32` |  |
        | 4 | 4 | `chunkZ` | `i32` |  |
        | 8 | 8 | `location` | `ChunkLocation` |  |
        """, Render("MainTableEntry", new LayoutOptions { Block = LayoutBlock.Entry, Level = 2 }));

    [Fact]
    public void ConditionalFieldsHaveNoOffsetAfterTheFirstVariableOne() => Assert.Equal("""
        | Offset | Size | Name | Type | Notes |
        |---:|---:|---|---|---|
        | 0 | 1..5 | `version` | `varint32` | Range: 1 to 3. |
        | - | 1..98304 | `minecraftVersion` | `Utf` |  |
        | - | 1 | `compression` | `u8` | 0 none, 1 Zstd, 2 Snappy, 3 ZLib. Only 0 can be read. At most 3. |
        | - | 4 | `compressedLength` | `i32` | Only present if `compression != 0`. |
        | - | 4 | `uncompressedLength` | `i32` | Only present if `compression != 0`. |
        | - | 10+ | `data` | `ChunkData(version, false)` | Only present if `compression == 0`. |
        | - | `compressedLength` | `compressedData` | `bytes[compressedLength]` | Only present if `compression != 0`. |
        | - | 0..511 | `padding` | `align(512)` | Padding up to a multiple of 512 bytes, counted from the start of `ChunkBlob`. The padding is zero bytes. Other bytes are ignored. |
        """, TableOf(Render("ChunkBlob", new LayoutOptions { Offsets = OffsetMode.Always })));

    [Fact]
    public void ALengthPrefixedStringFallsApartIntoRows() => Assert.Equal("""
        | Size | Name | Type | Notes |
        |---:|---|---|---|
        | 1..3 | (length) | `varint32` | Number of bytes of the string. At most 98301. |
        | 0..98301 | (characters) | `string(utf8)` | The characters of the string, in UTF-8. At most 32767 characters. |
        """, TableOf(Render("Utf")));

    [Fact]
    public void AnAliasHasAParagraph() => Assert.Equal("""
        Alias of `ChunkLocation[1024]`. Size: 8192 bytes. Byte order: big endian.
        """, Render("SectionTable", new LayoutOptions { Anchor = false }));

    [Fact]
    public void ABitStructCountsBits() => Assert.Equal("""
        <a id="fs-RleNode"></a>Made of bits, most significant bit first. Size: 2 or more bits. Bit offsets are counted from the start of the structure.

        Parameters: `width` (`u8`).

        Weight in a list with a total: `marker < 2 ? count : (marker == 2 ? 1 : 2)`.

        | Bit | Bits | Name | Type | Notes |
        |---:|---:|---|---|---|
        | 0 | 2 | `marker` | `uint(2)` |  |
        | 2 | 4..44 | `count` | `bitvar(3)` | Only present if `marker < 2`. At least 1. |
        | - | `count * width` | `indices` | `uint(width)[count]` | Only present if `marker == 0`. |
        | - | `width` | `index` | `uint(width)` | Only present if `marker != 0`. |
        """, Render("RleNode"));

    [Fact]
    public void APacketNamesItsIdAndProtocols() => Assert.StartsWith(
        "<a id=\"fs-SetBlock\"></a>Packet id `0x27` (groups `play`, `clientbound`; protocol `play_clientbound`). Size: 27 to 31 bytes. Byte order: big endian. Offsets are counted from the start of the packet data.\n\nProtocol `play_clientbound`: Packets the server sends while the game is running.\n\n| Offset |",
        Render("SetBlock"));

    [Fact]
    public void ExplicitByteOrdersNeedNoSentence() => Assert.StartsWith("<a id=\"fs-GpuCell\"></a>Size: 28 bytes. Offsets are counted from the start of the structure.\n\n| Offset |", Render("GpuCell"));

    [Fact]
    public void AnEnumHasValuesAndNames() => Assert.Equal("""
        <a id="fs-JournalPhase"></a>Enum on `i32` (4 bytes, big endian). Values that are not listed are kept.

        | Value | Name | Notes |
        |---:|---|---|
        | 0 | `clear` |  |
        | 1 | `prepared` |  |
        """, Render("JournalPhase"));

    [Fact]
    public void ABitFieldHasBitRanges() => Assert.Equal("""
        <a id="fs-Sides"></a>Bit field on `u16` (2 bytes, big endian). The first member is in the most significant bits.

        | Bits | Width | Name | Type | Notes |
        |---:|---:|---|---|---|
        | 15 | 1 | `open` | `bool` |  |
        | 14..12 | 3 | `rotation` | `Rotation` | Quarter turns. |
        | 11..7 | 5 | `offset` | `signed` |  |
        | 6..0 | 7 | (unused) |  |  |
        """, Render("Sides"));

    [Fact]
    public void AVariantListsItsCases() => Assert.Equal("""
        <a id="fs-LightNode"></a>Variant made of bits, most significant bit first. Tag: `uint(2)` (2 bits). Size: 6 or more bits. The sizes of the cases do not include the tag.

        | Tag | Case | Type | Bits | Weight | Notes |
        |---|---|---|---:|---|---|
        | `0b00` | `arbitrary` | `LightArbitrary` | 4+ | `count` |  |
        | `0b01` | `repeat` | `LightRun` | 8..48 | `count` |  |
        | `0b10` | `increasing` | `LightRun` | 8..48 | `count` |  |
        | `0b11` | `decreasing` | `LightRun` | 8..48 | `count` |  |
        """, Render("LightNode"));

    [Fact]
    public void ExpandedCasesGetATableEachAndSharedPayloadsPointBack() => Assert.Equal("""
        <a id="fs-LightNode"></a>Variant made of bits, most significant bit first. Tag: `uint(2)` (2 bits). Size: 6 or more bits. The sizes of the cases do not include the tag.

        | Tag | Case | Type | Bits | Weight | Notes |
        |---|---|---|---:|---|---|
        | `0b00` | `arbitrary` | `LightArbitrary` | 4+ | `count` |  |
        | `0b01` | `repeat` | `LightRun` | 8..48 | `count` |  |
        | `0b10` | `increasing` | `LightRun` | 8..48 | `count` |  |
        | `0b11` | `decreasing` | `LightRun` | 8..48 | `count` |  |

        #### Case `arbitrary` (tag 0b00)

        Bit offsets are counted from the start of the case.

        | Bit | Bits | Name | Type | Notes |
        |---:|---:|---|---|---|
        | 0 | 2 | (tag) | `uint(2)` | Always `0b00`. |
        | 2 | 4..44 | `count` | `bitvar(3)` | At least 1. |
        | - | `count * 4` | `nibbles` | `uint(4)[count]` |  |

        #### Case `repeat` (tag 0b01)

        Bit offsets are counted from the start of the case.

        | Bit | Bits | Name | Type | Notes |
        |---:|---:|---|---|---|
        | 0 | 2 | (tag) | `uint(2)` | Always `0b01`. |
        | 2 | 4 | `value` | `uint(4)` |  |
        | 6 | 4..44 | `count` | `bitvar(3)` | At least 1. |

        #### Case `increasing` (tag 0b10)

        Same as case `repeat`.

        #### Case `decreasing` (tag 0b11)

        Same as case `repeat`.
        """, Render("LightNode", new LayoutOptions { Cases = CaseMode.Expand, Level = 3 }));

    [Fact]
    public void AVariantWithAnExternalTagSaysWhoGivesIt() => Assert.Contains(
        "The tag is not stored in the variant: the field that uses it gives it. Size: 8 or more bytes.\n\nUsed by `Journal.body` (tag: `kind`).\n\n",
        Render("JournalBody", new LayoutOptions { Anchor = false }));

    // ------------------------------------------------------------------ options

    private static string TableOf(string block) => block[(block.IndexOf("\n\n| ", StringComparison.Ordinal) + 2)..];

    [Fact]
    public void AnEmptyOffsetColumnIsLeftOutUnlessAsked()
    {
        var two = Project("""
            struct: T
            fields:
              - {name: x, type: u8}
              - {name: y, type: u8}
              - {name: n, type: varint32}
              - {name: a, type: "u8[n]"}
            """);
        Assert.StartsWith("| Offset | Size |", TableOf(Render("T", project: two)));
        var one = Project("""
            struct: T
            fields:
              - {name: n, type: varint32}
              - {name: a, type: "u8[n]"}
              - {name: b, type: varint32}
            """);
        Assert.StartsWith("| Size | Name |", TableOf(Render("T", project: one)));
        Assert.StartsWith("| Offset | Size |", TableOf(Render("T", new LayoutOptions { Offsets = OffsetMode.Always }, project: one)));
        Assert.StartsWith("| Size | Name |", TableOf(Render("T", new LayoutOptions { Offsets = OffsetMode.None }, project: two)));
    }

    [Fact]
    public void ColumnsOrderAndOffsetModesApply() => Assert.Equal("""
        | Offset | Name | Size |
        |---:|---|---:|
        | 0x0 | `x` | 0x4 |
        | 0x4 | `z` | 0x4 |
        | 0x8 | `oldLocation` | 0x8 |
        | 0x10 | `oldSize` | 0x4 |
        | 0x14 | `newLocation` | 0x8 |
        | 0x1c | `newSize` | 0x4 |
        | 0x20 | `crc` | 0x4 |
        """, TableOf(Render("JournalRecord", new LayoutOptions
        {
            Base = NumberBase.Hex,
            Columns = [LayoutColumn.Offset, LayoutColumn.Name, LayoutColumn.Size],
        })));

    [Fact]
    public void NoOffsetsLeavesTheColumnOut() =>
        Assert.StartsWith("| Size | Name | Type | Notes |", TableOf(Render("JournalRecord", new LayoutOptions { Offsets = OffsetMode.None })));

    [Fact]
    public void RelativeOffsetsCountFromRowsThatAreAlwaysThereAndHiddenRowsAreNotNamed()
    {
        var project = Project("struct: T\nfields:\n  - {name: n, type: varint32}\n  - {name: a, type: u8}\n  - {name: c, type: u8, if: \"a == 1\"}\n  - {name: d, type: u8}\n  - {name: e, type: varint32}\n  - {name: f, type: u8}\n  - {name: g, type: u8}\n");
        var table = TableOf(Render("T", new LayoutOptions { Offsets = OffsetMode.Relative }, project: project));
        Assert.Contains("| 0 | 1..5 | `n` |", table);
        Assert.Contains("| after `n` | 1 | `a` |", table);
        Assert.Contains("| after `n` + 1 | 1 | `c` |", table);
        // c may be missing, so what follows it can't be said to follow a or c: there is nothing to count from until e.
        Assert.Contains("| - | 1 | `d` |", table);
        Assert.Contains("| - | 1..5 | `e` |", table);
        Assert.Contains("| after `e` | 1 | `f` |", table);
        Assert.Contains("| after `e` + 1 | 1 | `g` |", table);
        var hidden = TableOf(Render("T", new LayoutOptions { Offsets = OffsetMode.Relative, Hide = ["e"] }, project: project));
        Assert.DoesNotContain("`e`", hidden);
        Assert.Contains("| - | 1 | `f` |", hidden);
        Assert.Contains("| - | 1 | `g` |", hidden);
    }

    [Fact]
    public void RelativeOffsetsNeverFollowARowThatMayBeMissing()
    {
        // data only exists with compression 0, and then neither length does; uncompressedLength follows compressedLength only if that is there.
        var table = TableOf(Render("ChunkBlob", new LayoutOptions { Offsets = OffsetMode.Relative }));
        Assert.DoesNotContain("after `compressedLength`", table);
        Assert.DoesNotContain("after `uncompressedLength`", table);
        Assert.Contains("| after `minecraftVersion` + 1 | 4 | `compressedLength` |", table);
        Assert.Contains("| - | 4 | `uncompressedLength` |", table);
        Assert.Contains("| - | 10+ | `data` |", table);
    }

    [Fact]
    public void RelativeOffsetsShowTheDistance()
    {
        var project = Project("struct: T\nfields:\n  - {name: n, type: varint32}\n  - {name: a, type: u8}\n  - {name: b, type: \"u16[n]\"}\n  - {name: c, type: u8}\n");
        var table = TableOf(Render("T", new LayoutOptions { Offsets = OffsetMode.Relative }, project: project));
        Assert.Contains("| 0 | 1..5 | `n` |", table);
        Assert.Contains("| after `n` | 1 | `a` |", table);
        Assert.Contains("| after `n` + 1 | `n * 2` | `b` |", table);
        Assert.Contains("| after `b` | 1 | `c` |", table);
    }

    [Fact]
    public void HiddenFieldsStillCountForTheOffsetsOfTheOthers()
    {
        var table = TableOf(Render("JournalRecord", new LayoutOptions { Hide = ["x", "oldLocation"] }));
        Assert.DoesNotContain("`x`", table);
        Assert.Contains("| 4 | 4 | `z` |", table);
        Assert.Contains("| 16 | 4 | `oldSize` |", table);
    }

    [Fact]
    public void TitlesReplaceNamesWhereThereAreSome()
    {
        var project = Project(
            "struct: Door\ntitle: The door\ndoc: A door.\nfields:\n  - {name: open, type: bool, title: Is open}\n  - {name: facing, type: u8}\n",
            "enum: Facing\ntype: u8\nvalues:\n  north: {value: 0, title: North side}\n  south: 1\n",
            "bitfield: Flags\ntype: u8\nfields:\n  - {name: lit, bits: 1, type: bool, title: Is lit}\n  - {name: rest, bits: 7}\n");
        var options = new LayoutOptions { Names = NameStyle.Title, Block = LayoutBlock.Entry };
        var door = Render("Door", options, project: project);
        Assert.StartsWith("### The door<a id=\"fs-Door\"></a>\n\nA door.\n\n", door);
        Assert.Contains("| Is open |", door);
        Assert.Contains("| `facing` |", door);
        Assert.Contains("| North side |", Render("Facing", options, project: project));
        Assert.Contains("| `south` |", Render("Facing", options, project: project));
        Assert.Contains("| Is lit |", Render("Flags", options, project: project));
        var byName = Render("Door", new LayoutOptions { Block = LayoutBlock.Entry }, project: project);
        Assert.StartsWith("### Door<a id", byName);
        Assert.Contains("| `open` |", byName);
    }

    [Fact]
    public void TypesLinkWhereTheResolverKnowsThem()
    {
        var table = Render("MainTableEntry", links: new LinkAll());
        Assert.Contains("| [`ChunkLocation`](#fs-ChunkLocation) |", table);
        Assert.Contains("| `i32` |", table);
        var composed = Render("ChunkBlob", links: new LinkAll());
        Assert.Contains("| [`ChunkData`](#fs-ChunkData)`(version, false)` |", composed);
        Assert.Contains("| [`Utf`](#fs-Utf) |", composed);
        var array = Render("SectionTable", links: new LinkAll());
        Assert.Contains("Alias of [`ChunkLocation`](#fs-ChunkLocation)`[1024]`.", array);
    }

    [Fact]
    public void LongArgumentsAreShortenedUnlessAskedNot()
    {
        var shortened = Render("Section");
        Assert.Contains("`sized(bits(RleRuns(cells, ...)), varint32)`", shortened);
        var full = Render("Section", new LayoutOptions { FullTypes = true });
        Assert.Contains("bitlen(localPaletteSize - 1)", full);
        Assert.DoesNotContain("...", full);
    }

    [Fact]
    public void ADescriptionCanBeLeftOutOfAnEntryOrPutInATable()
    {
        Assert.DoesNotContain("The first 32 bytes", Render("MainHeader", new LayoutOptions { Block = LayoutBlock.Entry, Doc = false }));
        Assert.Contains("The first 32 bytes", Render("MainHeader", new LayoutOptions { Doc = true }));
        Assert.DoesNotContain("The first 32 bytes", Render("MainHeader"));
    }

    [Fact]
    public void WithoutAnAnchorThereIsNoElement() => Assert.DoesNotContain("<a ", Render("MainHeader", new LayoutOptions { Block = LayoutBlock.Entry, Anchor = false }));

    [Fact]
    public void AnAliasCanStayAParagraph()
    {
        Assert.Contains("| (length) |", Render("Utf"));
        var paragraph = Render("Utf", new LayoutOptions { Alias = AliasMode.Paragraph });
        Assert.DoesNotContain("| Size |", paragraph);
        Assert.Contains("Alias of `string(utf8, varint32, max 32767)`. Size: 1 to 98304 bytes.", paragraph);
    }

    [Fact]
    public void PipesInExpressionsAreEscapedInTheCells()
    {
        var table = Render("HeightmapNode");
        Assert.Contains("`marker == 1 \\|\\| marker == 2`", table);
    }

    [Fact]
    public void AStructWithoutFieldsSaysSo() =>
        Assert.EndsWith("\n\nIt has no fields.", Render("T", project: Project("struct: T\nfields: []\n")));

    // ------------------------------------------------------------------ properties

    [Fact]
    public void EveryDefinitionOfTheFixtureRendersTheSameWayTwice()
    {
        var project = Fixture.Value;
        var other = FormatProject.Load(TestPaths.Docs);
        var options = new LayoutOptions { Block = LayoutBlock.Entry, Cases = CaseMode.Expand };
        foreach (var definition in project.Types.Values)
        {
            var first = new LayoutMarkdown(project).Render(definition, options, new LinkAll());
            var second = new LayoutMarkdown(other).Render(other.Find(definition.Name)!, options, new LinkAll());
            Assert.Equal(first, second);
        }
    }

    [Theory]
    [InlineData("docs")]
    [InlineData("java")]
    public void RenderedTextIsCleanMarkdown(string which)
    {
        var project = which == "docs" ? Fixture.Value : FormatProject.Load(TestPaths.JavaSample);
        foreach (var definition in project.Types.Values)
        foreach (var options in new[]
                 {
                     new LayoutOptions { Block = LayoutBlock.Entry, Cases = CaseMode.Expand, Offsets = OffsetMode.Always },
                     new LayoutOptions { Base = NumberBase.Hex, Offsets = OffsetMode.Relative, FullTypes = true },
                 })
        {
            var text = new LayoutMarkdown(project).Render(definition, options, new LinkAll());
            Assert.DoesNotContain('\r', text);
            Assert.DoesNotContain('\t', text);
            Assert.False(text.StartsWith('\n') || text.EndsWith('\n'), definition.Name);
            Assert.DoesNotContain("\n\n\n", text);
            foreach (var line in text.Split('\n'))
            {
                Assert.Equal(line.TrimEnd(), line);
                if (line.StartsWith('|')) Assert.True(line.EndsWith('|'), $"{definition.Name}: {line}");
            }

            AssertTableShapes(definition.Name, text);
        }
    }

    /// <summary>Every row of a table has as many cells as its header, counting only the pipes that are not escaped and not in a code span.</summary>
    private static void AssertTableShapes(string name, string text)
    {
        var width = 0;
        foreach (var line in text.Split('\n'))
        {
            if (!line.StartsWith('|'))
            {
                width = 0;
                continue;
            }

            var cells = CountCells(line);
            if (width == 0) width = cells;
            Assert.True(cells == width, $"{name}: {cells} cells instead of {width} in {line}");
        }
    }

    private static int CountCells(string line)
    {
        var pipes = 0;
        var inCode = 0;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '\\' && i + 1 < line.Length && line[i + 1] == '|')
            {
                i++;
                continue;
            }

            if (c == '`')
            {
                var run = 1;
                while (i + run < line.Length && line[i + run] == '`') run++;
                inCode = inCode == 0 ? run : inCode == run ? 0 : inCode;
                i += run - 1;
                continue;
            }

            if (c == '|' && inCode == 0) pipes++;
        }

        return pipes - 1;
    }
}

/// <summary>The escaping of text for markdown.</summary>
public class MarkdownEscapeTests
{
    [Theory]
    [InlineData("a\r\nb\rc", "a\nb\nc")]
    [InlineData("  a  \n  b  \n", "a\n  b")]
    [InlineData("a\tb", "a    b")]
    [InlineData("", "")]
    public void NormalizeUsesLfAndTrims(string text, string expected) => Assert.Equal(expected, MarkdownEscape.Normalize(text));

    [Theory]
    [InlineData("a", "`a`")]
    [InlineData("a|b", "`a\\|b`")]
    [InlineData("a`b", "``a`b``")]
    [InlineData("`a", "`` `a ``")]
    [InlineData("a``b`", "``` a``b` ```")]
    [InlineData(" a ", "`  a  `")]
    [InlineData("a\nb", "`a b`")]
    public void CodeSpansGetAFenceThatFits(string text, string expected) => Assert.Equal(expected, MarkdownEscape.CodeSpan(text));

    [Fact]
    public void OutsideATableAPipeStaysInACodeSpan() => Assert.Equal("`a|b`", MarkdownEscape.CodeSpan("a|b", cell: false));

    [Theory]
    [InlineData("a|b", "a\\|b")]
    [InlineData("a \\| b", "a \\| b")]
    [InlineData("<b>x</b>", "&lt;b&gt;x&lt;/b&gt;")]
    [InlineData("one\ntwo", "one<br>two")]
    [InlineData("one\n\ntwo", "one<br><br>two")]
    [InlineData("`a|b` and c|d", "`a\\|b` and c\\|d")]
    [InlineData("`<x>` <y>", "`<x>` &lt;y&gt;")]
    [InlineData("``a`|b``", "``a`\\|b``")]
    [InlineData("a ` b | c", "a \\` b \\| c")]
    public void CellsEscapeWhatBreaksATable(string text, string expected) => Assert.Equal(expected, MarkdownEscape.Cell(text));

    [Fact]
    public void AnEscapedPipeInACodeSpanIsNotEscapedTwice() => Assert.Equal("`a\\|b`", MarkdownEscape.Cell("`a\\|b`"));
}
