using System.Globalization;
using System.Text.Json.Nodes;
using FormatStudio.Codegen;
using FormatStudio.Codegen.Docs;
using FormatStudio.Model;

namespace FormatStudio.Tests.Docs;

/// <summary>Documents put together from templates and definitions: placement, order, links, indexes, references, errors.</summary>
public class DocComposerTests
{
    private static DocKit Kit(Dictionary<string, string> templates, params string[] definitions) =>
        new(definitions.Length == 0 ? [DocKit.Header, DocKit.Entry, DocKit.Kind, DocKit.Pair, DocKit.Block] : definitions, templates);

    private static GeneratedOutput Run(Dictionary<string, string> templates, JsonObject? options = null, params string[] definitions) =>
        Kit(templates, definitions).Generate(options);

    private static string Doc(Dictionary<string, string> templates, string path = "Main.md", JsonObject? options = null, params string[] definitions)
    {
        var output = Run(templates, options, definitions);
        Assert.Empty(DocKit.Errors(output));
        return DocKit.Content(output, path);
    }

    private static string Body(string content) => content[(content.IndexOf('\n') + 2)..];

    private static Dictionary<string, string> One(string template) => new() { ["docs/Main.fsdoc.md"] = template };

    private static IEnumerable<string> Headings(string content) => content.Split('\n').Where(l => l.StartsWith('#'));

    private static int Count(string text, string part) => text.Split(part).Length - 1;

    // ------------------------------------------------------------------ the file

    [Fact]
    public void TheFileStartsWithTheMarkerAndNamesItsTemplate()
    {
        var content = Doc(One("# Title\n"));
        Assert.Equal("<!-- format-studio:generated from docs/Main.fsdoc.md. Edit that file, not this one. -->\n\n# Title\n", content);
    }

    [Fact]
    public void AnEmptyTemplateIsJustTheMarker() =>
        Assert.Equal("<!-- format-studio:generated from docs/Main.fsdoc.md. Edit that file, not this one. -->\n", Doc(One("")));

    [Theory]
    [InlineData("\n\n# Title\n")]
    [InlineData("  \n\t\n# Title\n")]
    [InlineData("\r\n\r\n# Title\r\n")]
    [InlineData("<!-- fs:skip Nothing -->\n\n# Title\n")]
    [InlineData("<!-- fs:remaining match=\"nothing*\" -->\n\n\n# Title\n")]
    [InlineData("\n<!-- fs:skip Nothing -->\n\n# Title\n")]
    public void BlankLinesAndEmptyDirectivesInFrontOfTheFirstLineAreNotCopied(string template) =>
        Assert.Equal("<!-- format-studio:generated from docs/Main.fsdoc.md. Edit that file, not this one. -->\n\n# Title\n", Doc(One(template)));

    [Fact]
    public void BlankLinesInFrontOfAGeneratedBlockAreNotCopied()
    {
        var content = Doc(One("\n\n<!-- fs:layout Kind -->\n"));
        Assert.StartsWith("<!-- format-studio:generated from docs/Main.fsdoc.md. Edit that file, not this one. -->\n\n<a id=\"fs-Kind\"></a>", content);
    }

    [Fact]
    public void LineEndingsAreLfAndThereIsOneFinalNewline()
    {
        var content = Doc(One("# A\r\n\r\ntext  \r\n\r\n\r\n"));
        Assert.DoesNotContain('\r', content);
        Assert.EndsWith("text  \n", content);
    }

    [Fact]
    public void AGeneratedBlockIsSeparatedFromTheLinesAroundIt()
    {
        var body = Body(Doc(One("before\n<!-- fs:layout Header -->\nafter\n<!-- fs:layout Kind -->\n<!-- fs:layout Block -->\n")));
        var lines = body.Split('\n');
        Assert.Equal(["before", ""], lines[..2]);
        var after = Array.IndexOf(lines, "after");
        Assert.Equal("", lines[after - 1]);
        Assert.Equal("", lines[after + 1]);
        Assert.DoesNotContain("\n\n\n", body);
    }

    [Fact]
    public void ADirectiveThatMakesNothingLeavesNoGap()
    {
        var body = Body(Doc(One("a\n<!-- fs:remaining match=\"nothing*\" -->\nb\n")));
        Assert.Equal("a\nb\n", body);
    }

    [Fact]
    public void TemplatesAreCopiedVerbatimApartFromDirectives()
    {
        var body = Body(Doc(One("  indented   \n\ttab\n<!-- other comment -->\n    <!-- fs:layout NotMe -->\n")));
        Assert.Equal("  indented   \n\ttab\n<!-- other comment -->\n    <!-- fs:layout NotMe -->\n", body);
    }

    // ------------------------------------------------------------------ placement

    [Fact]
    public void LayoutMakesTheTableOfEachNameInOrder()
    {
        var content = Doc(One("<!-- fs:layout Pair Header -->\n"));
        Assert.True(content.IndexOf("fs-Pair", StringComparison.Ordinal) < content.IndexOf("fs-Header", StringComparison.Ordinal));
        Assert.Contains("| 0 | 4 | `magic` | `i32` | Always the same. Always `0x4d434353`. |", content);
    }

    [Fact]
    public void ATableHasNoHeadingAndAnEntryHasOne()
    {
        var content = Doc(One("<!-- fs:layout Header -->\n\n<!-- fs:layout Entry as=entry level=2 -->\n"));
        Assert.Equal(["## Entry<a id=\"fs-Entry\"></a>"], Headings(content));
        Assert.Contains("One entry; it has a list.", content);
    }

    [Fact]
    public void TheDescriptionIsInAnEntryAndOnRequest()
    {
        Assert.DoesNotContain("It starts the file.", Doc(One("<!-- fs:layout Header -->")));
        Assert.Contains("It starts the file.", Doc(One("<!-- fs:layout Header doc=true -->")));
        Assert.DoesNotContain("It starts the file.", Doc(One("<!-- fs:layout Header as=entry doc=false -->")));
    }

    [Fact]
    public void RemainingTakesWhatNoLayoutHasInTheOrderOfTheNames()
    {
        var content = Doc(One("<!-- fs:layout Pair -->\n\n<!-- fs:remaining -->\n"));
        Assert.Equal(
            ["### Block<a id=\"fs-Block\"></a>", "### Entry<a id=\"fs-Entry\"></a>", "### Header<a id=\"fs-Header\"></a>", "### Kind<a id=\"fs-Kind\"></a>"],
            Headings(content));
        Assert.DoesNotContain("### Pair", content);
    }

    [Fact]
    public void ALayoutBelowARemainingStillKeepsItsDefinitionOutOfIt()
    {
        var content = Doc(One("<!-- fs:remaining -->\n\n<!-- fs:layout Header -->\n"));
        Assert.DoesNotContain("### Header", content);
        Assert.Contains("fs-Header", content);
    }

    [Fact]
    public void RemainingCanOrderBySourceFile()
    {
        var kit = new DocKit([], One("<!-- fs:remaining -->"));
        kit.Write("types/a/Zed.yaml", "struct: Zed\nfields:\n  - {name: a, type: u8}\n");
        kit.Write("types/b/Aaa.yaml", "struct: Aaa\nfields:\n  - {name: a, type: u8}\n");
        Assert.Equal(["### Aaa<a id=\"fs-Aaa\"></a>", "### Zed<a id=\"fs-Zed\"></a>"], Headings(DocKit.Content(kit.Generate(), "Main.md")));
        var bySource = DocKit.Content(kit.Generate(new JsonObject { ["order"] = "source" }), "Main.md");
        Assert.Equal(["### Zed<a id=\"fs-Zed\"></a>", "### Aaa<a id=\"fs-Aaa\"></a>"], Headings(bySource));
        kit.Write("docs/Main.fsdoc.md", "<!-- fs:remaining order=source -->");
        Assert.Equal(["### Zed<a id=\"fs-Zed\"></a>", "### Aaa<a id=\"fs-Aaa\"></a>"], Headings(DocKit.Content(kit.Generate(), "Main.md")));
    }

    [Fact]
    public void SkipKeepsDefinitionsOutOfRemainingAndOutOfTheWarning()
    {
        var output = Run(One("<!-- fs:skip Kind Bl* -->\n<!-- fs:remaining -->\n"));
        Assert.DoesNotContain(output.Diagnostics, d => d.Severity != Severity.Info);
        var content = DocKit.Content(output, "Main.md");
        Assert.DoesNotContain("fs-Kind", content);
        Assert.DoesNotContain("fs-Block", content);
        Assert.Contains("fs-Header", content);
    }

    [Fact]
    public void SkipAppliesToTheWholeProjectNotJustWhatFollows()
    {
        var content = DocKit.Content(Run(new()
        {
            ["docs/A.fsdoc.md"] = "<!-- fs:remaining -->",
            ["docs/B.fsdoc.md"] = "<!-- fs:skip Kind -->",
        }), "A.md");
        Assert.DoesNotContain("fs-Kind", content);
    }

    [Fact]
    public void ASkipThatMatchesNothingIsInfo()
    {
        var output = Run(One("<!-- fs:skip Nothing -->\n<!-- fs:remaining -->"));
        Assert.Contains(output.Diagnostics,
            d => d is { Severity: Severity.Info } && d.Message == "fs:skip Nothing matches no definition" && d.Source == new SourceLocation("docs/Main.fsdoc.md", 1, 1));
    }

    [Fact]
    public void AGlobMatchesTheSourceFileNameAndQualifiedName()
    {
        var content = Doc(One("<!-- fs:layout Pair -->\n<!-- fs:remaining match=\"types/En*,Ki?d\" -->\n"));
        Assert.Equal(["### Entry<a id=\"fs-Entry\"></a>", "### Kind<a id=\"fs-Kind\"></a>"], Headings(content));
    }

    [Fact]
    public void ADoubleStarMatchesAcrossFolders()
    {
        var kit = Kit(One("<!-- fs:remaining match=\"types/**/*.yaml\" -->"));
        kit.Write("types/deep/er/Deep.yaml", "struct: Deep\nfields:\n  - {name: a, type: u8}\n");
        Assert.Contains("fs-Deep", DocKit.Content(kit.Generate(), "Main.md"));
        kit.Write("docs/Main.fsdoc.md", "<!-- fs:remaining match=\"types/*.yaml\" -->");
        var content = DocKit.Content(kit.Generate(), "Main.md");
        Assert.DoesNotContain("fs-Deep", content);
        Assert.Contains("fs-Header", content);
    }

    [Fact]
    public void KindAndExcludeNarrowDownRemaining()
    {
        var content = Doc(One("<!-- fs:remaining kind=struct,enum exclude=Pair,Entry -->"));
        Assert.Equal(["### Header<a id=\"fs-Header\"></a>", "### Kind<a id=\"fs-Kind\"></a>"], Headings(content));
    }

    [Fact]
    public void GroupingByKindMakesSubheadingsOneLevelAbove()
    {
        var content = Doc(One("<!-- fs:remaining group=kind level=3 -->"));
        Assert.Equal(
        [
            "## Structs", "### Entry<a id=\"fs-Entry\"></a>", "### Header<a id=\"fs-Header\"></a>", "### Pair<a id=\"fs-Pair\"></a>",
            "## Enums", "### Kind<a id=\"fs-Kind\"></a>", "## Aliases", "### Block<a id=\"fs-Block\"></a>",
        ], Headings(content));
    }

    [Fact]
    public void PacketsAndVariantsAndBitFieldsHaveGroupsToo()
    {
        var content = Doc(One("<!-- fs:remaining group=kind level=2 -->"), definitions:
        [
            "packet: Ping\nid: 1\ngroups: [play]\nfields:\n  - {name: a, type: u8}\n",
            "variant: Choice\ntag: u8\ncases:\n  - {name: one, tag: 1, type: u8}\n",
            "bitfield: Bits\ntype: u8\nfields:\n  - {name: low, bits: 4}\n",
        ]);
        Assert.Equal(
            ["# Packets", "## Ping<a id=\"fs-Ping\"></a>", "# Variants", "## Choice<a id=\"fs-Choice\"></a>", "# Bit fields", "## Bits<a id=\"fs-Bits\"></a>"],
            Headings(content));
    }

    [Fact]
    public void RemainingThatMatchesNothingIsInfoAndMakesNoOutput()
    {
        var output = Run(One("<!-- fs:layout Header Entry Kind Pair Block -->\n<!-- fs:remaining -->\n"));
        Assert.Contains(output.Diagnostics, d => d is { Severity: Severity.Info } && d.Message == "fs:remaining matches no definition");
        Assert.DoesNotContain(output.Diagnostics, d => d.Severity != Severity.Info);
    }

    [Fact]
    public void TheFirstRemainingInDocumentOrderTakesADefinition()
    {
        var output = Run(new()
        {
            ["docs/B.fsdoc.md"] = "<!-- fs:remaining -->",
            ["docs/A.fsdoc.md"] = "<!-- fs:remaining kind=enum,alias -->",
        });
        Assert.Equal(["### Block<a id=\"fs-Block\"></a>", "### Kind<a id=\"fs-Kind\"></a>"], Headings(DocKit.Content(output, "A.md")));
        Assert.DoesNotContain("<a id=\"fs-Kind\">", DocKit.Content(output, "B.md"));
        Assert.Contains("fs-Header", DocKit.Content(output, "B.md"));
    }

    [Fact]
    public void ADefinitionPlacedTwiceHasOneAnchorPerDocument()
    {
        var output = Run(new()
        {
            ["docs/A.fsdoc.md"] = "<!-- fs:layout Header -->\n\n<!-- fs:layout Header -->\n",
            ["docs/B.fsdoc.md"] = "<!-- fs:layout Header -->\n",
        });
        Assert.Equal(1, Count(DocKit.Content(output, "A.md"), "<a id=\"fs-Header\"></a>"));
        Assert.Equal(1, Count(DocKit.Content(output, "B.md"), "<a id=\"fs-Header\"></a>"));
        Assert.Equal(2, Count(DocKit.Content(output, "A.md"), "| `magic` |"));
    }

    [Fact]
    public void LibraryDefinitionsNeedANameOrLibrariesTrue()
    {
        var kit = new DocKit([DocKit.Header], new Dictionary<string, string> { ["docs/Main.fsdoc.md"] = "<!-- fs:layout Header -->\n<!-- fs:layout minecraft.BlockPos -->\n<!-- fs:remaining -->" },
            "dependencies:\n  - library: minecraft\n");
        var content = DocKit.Content(kit.Generate(), "Main.md");
        Assert.Contains("fs-minecraft-BlockPos", content);
        kit.Write("docs/Main.fsdoc.md", "<!-- fs:remaining libraries=true match=\"minecraft.Block*\" -->");
        Assert.Contains("fs-minecraft-BlockPos", DocKit.Content(kit.Generate(), "Main.md"));
    }

    // ------------------------------------------------------------------ links

    [Fact]
    public void ATypeInTheSameDocumentLinksToItsAnchor()
    {
        var content = Doc(One("<!-- fs:layout Pair Kind Header -->"));
        Assert.Contains("| 0 | 1 | `kind` | [`Kind`](#fs-Kind) |", content);
        Assert.Contains("| 1 | 7 | `header` | [`Header`](#fs-Header) |", content);
    }

    [Fact]
    public void ATypeInAnotherDocumentLinksThereAndTheSameDocumentWins()
    {
        var output = Run(new()
        {
            ["docs/A.fsdoc.md"] = "<!-- fs:layout Pair -->",
            ["docs/B.fsdoc.md"] = "<!-- fs:layout Kind Header -->",
            ["docs/C.fsdoc.md"] = "<!-- fs:layout Header Pair -->",
        });
        var a = DocKit.Content(output, "A.md");
        Assert.Contains("[`Kind`](B.md#fs-Kind)", a);
        Assert.Contains("[`Header`](B.md#fs-Header)", a);
        Assert.Contains("[`Header`](#fs-Header)", DocKit.Content(output, "C.md"));
        Assert.Contains("[`Kind`](B.md#fs-Kind)", DocKit.Content(output, "C.md"));
    }

    [Fact]
    public void LinksBetweenFoldersAreRelative()
    {
        var output = Run(new()
        {
            ["docs/A.fsdoc.md"] = "<!-- fs:layout Header -->",
            ["docs/sub/B.fsdoc.md"] = "<!-- fs:layout Pair -->",
            ["docs/sub/deep/C.fsdoc.md"] = "<!-- fs:layout Kind -->",
        });
        Assert.Contains("[`Header`](../A.md#fs-Header)", DocKit.Content(output, "sub/B.md"));
        Assert.Contains("[`Kind`](deep/C.md#fs-Kind)", DocKit.Content(output, "sub/B.md"));
    }

    [Fact]
    public void ALinkToADocumentWithSpecialCharactersInItsNameIsPercentEncoded()
    {
        var output = Run(new()
        {
            ["docs/a#b 50%.fsdoc.md"] = "<!-- fs:layout Header -->",
            ["docs/sub/[x] ue.fsdoc.md"] = "<!-- fs:layout Pair -->",
        });
        Assert.Empty(DocKit.Errors(output));
        Assert.Contains("[`Header`](../a%23b%2050%25.md#fs-Header)", DocKit.Content(output, "sub/[x] ue.md"));
    }

    [Theory]
    [InlineData("A.md", "B.md", "B.md")]
    [InlineData("a/A.md", "B.md", "../B.md")]
    [InlineData("a/b/A.md", "a/C.md", "../C.md")]
    [InlineData("a/A.md", "a/x/B.md", "x/B.md")]
    [InlineData("a/A.md", "b/B.md", "../b/B.md")]
    [InlineData("A.md", "My doc (1).md", "My%20doc%20%281%29.md")]
    [InlineData("docs/b/B.md", "docs/a#b 50%.md", "../a%23b%2050%25.md")]
    [InlineData("A.md", "what?.md", "what%3F.md")]
    [InlineData("a/A.md", "sub/[x] ue.md", "../sub/%5Bx%5D%20ue.md")]
    [InlineData("A.md", "a_b-c.d~e/f.md", "a_b-c.d~e/f.md")]
    public void RelativeLinks(string from, string to, string expected) => Assert.Equal(expected, DocComposer.RelativeLink(from, to));

    [Fact]
    public void ATypeNoDocumentHasIsPlainCode()
    {
        var content = Doc(One("<!-- fs:layout Pair -->"));
        Assert.Contains("| 0 | 1 | `kind` | `Kind` |", content);
    }

    // ------------------------------------------------------------------ index and conventions

    [Fact]
    public void TheIndexListsTheDefinitionsWithTheirFirstSentence()
    {
        var content = Doc(One("<!-- fs:layout Header Entry Pair -->\n\n<!-- fs:index -->\n"));
        Assert.Contains("- [`Entry`](#fs-Entry) - One entry; it has a list.\n- [`Header`](#fs-Header) - The header.\n- [`Pair`](#fs-Pair)\n", content);
    }

    [Fact]
    public void TheIndexCanBeOfTheDocumentOrOfEverything()
    {
        var templates = new Dictionary<string, string>
        {
            ["docs/A.fsdoc.md"] = "<!-- fs:layout Header -->\n<!-- fs:index scope=document -->",
            ["docs/B.fsdoc.md"] = "<!-- fs:layout Kind Entry -->\n<!-- fs:index kind=enum,struct match=\"*n*\" exclude=Header -->",
        };
        var output = Run(templates);
        Assert.Contains("- [`Header`](#fs-Header) - The header.", DocKit.Content(output, "A.md"));
        Assert.DoesNotContain("Kind", DocKit.Content(output, "A.md"));
        var b = DocKit.Content(output, "B.md");
        Assert.Contains("- [`Entry`](#fs-Entry) - One entry; it has a list.\n- [`Kind`](#fs-Kind) - What an entry is.\n", b);
        Assert.DoesNotContain("[`Header`]", b);
    }

    [Fact]
    public void ADefinitionPlacedTwiceInADocumentIsInTheIndexOnce()
    {
        var output = Run(new()
        {
            ["docs/A.fsdoc.md"] = "<!-- fs:layout Header -->\n\n<!-- fs:layout Header Kind Header -->\n\n<!-- fs:index scope=document -->\n",
            ["docs/B.fsdoc.md"] = "<!-- fs:layout Header -->\n\n<!-- fs:index -->\n",
        });
        var a = DocKit.Content(output, "A.md");
        Assert.Equal(1, Count(a, "- [`Header`](#fs-Header)"));
        Assert.Equal(1, Count(a, "- [`Kind`](#fs-Kind)"));
        // The index of everything lists it once too, although two documents place it and one of them three times.
        Assert.Equal(1, Count(DocKit.Content(output, "B.md"), "- [`Header`]("));
    }

    [Fact]
    public void TheIndexOfAllLinksIntoOtherDocuments()
    {
        var output = Run(new()
        {
            ["docs/A.fsdoc.md"] = "<!-- fs:layout Header -->",
            ["docs/sub/B.fsdoc.md"] = "<!-- fs:index -->",
        });
        Assert.Contains("- [`Header`](../A.md#fs-Header) - The header.", DocKit.Content(output, "sub/B.md"));
    }

    [Theory]
    [InlineData("One. Two.", "One.")]
    [InlineData("No stop", "No stop")]
    [InlineData("Uses e.g. a thing. More.", "Uses e.g. a thing.")]
    [InlineData("Ends in type.g. Then more.", "Ends in type.g.")]
    [InlineData("(e.g. a thing). More.", "(e.g. a thing).")]
    [InlineData("Is it? Yes.", "Is it?")]
    [InlineData("First line\nsecond line. Third.\n\nOther paragraph.", "First line second line.")]
    [InlineData("Version 1.5 is meant. Next.", "Version 1.5 is meant.")]
    [InlineData("  \n", "")]
    [InlineData("Reads `a. b` and `c`. Then more.", "Reads `a. b` and `c`.")]
    [InlineData("Reads ``a ` b. c`` now! Next.", "Reads ``a ` b. c`` now!")]
    [InlineData("See [the a. b doc](x.md#y. z) now. Next.", "See [the a. b doc](x.md#y. z) now.")]
    [InlineData("![an. image](a.png) is shown. Next.", "![an. image](a.png) is shown.")]
    [InlineData("Link [`a. b`](c(d). e) here. Next.", "Link [`a. b`](c(d). e) here.")]
    [InlineData("A lone ` tick. Next.", "A lone ` tick.")]
    [InlineData("A lone [bracket. Next.", "A lone [bracket.")]
    [InlineData("Escaped \\` tick. Next.", "Escaped \\` tick.")]
    [InlineData("Is `x`? Yes. No.", "Is `x`?")]
    [InlineData("Ends with `code.`", "Ends with `code.`")]
    [InlineData("Say e.g. `a. b` or i.e. `c`. Next.", "Say e.g. `a. b` or i.e. `c`.")]
    public void TheSummaryIsTheFirstSentence(string doc, string expected) => Assert.Equal(expected, DocComposer.Summary(doc));

    [Fact]
    public void TheIndexCanUseTitlesAndOrderBySource()
    {
        var content = Doc(One("<!-- fs:layout Header Entry -->\n<!-- fs:index names=title order=source -->"), definitions:
        [
            "struct: Header\ntitle: The header\nfields:\n  - {name: a, type: u8}\n",
            "struct: Entry\nfields:\n  - {name: a, type: u8}\n",
        ]);
        Assert.Contains("- [`Entry`](#fs-Entry)\n- [The header](#fs-Header)\n", content);
    }

    [Fact]
    public void ConventionsSayWhatTheProjectDefaultsAre()
    {
        var content = Doc(One("<!-- fs:conventions -->"));
        Assert.Equal(
            "Numbers are big endian unless a type says otherwise. Strings, bytes, arrays and maps that do not state a length start with their length, "
            + "written as `varuint32`, unless a type names its prefix. Strings are UTF-8 unless a type names an encoding. "
            + "Padding that differs from what a writer writes is a warning unless a field names its check.\n", Body(content));
    }

    // ------------------------------------------------------------------ references

    [Fact]
    public void ReferencesInProseAreReplaced()
    {
        var body = Body(Doc(One("The header has [[size:Header]] bytes: [[size:Header.count]] for `count`, at [[offset:Header.count]]. Magic [[value:Header.magic]].\n")));
        Assert.Equal("The header has 7 bytes: 2 for `count`, at 4. Magic 0x4d434353.\n", body);
    }

    [Fact]
    public void ReferencesNeedNoLayoutOfTheDefinition() =>
        Assert.Equal("[[ is text, 5\n", Body(Doc(One("\\[[ is text, [[size:Block]]\n"))));

    [Fact]
    public void ReferencesAreNotReplacedInCodeSpansFencesOrWhenEscaped()
    {
        var text = "`[[size:Header]]` and ``[[size:Header]] ` x`` and \\[[size:Header]] but [[size:Header]]\n```\n[[size:Header]]\n```\n";
        Assert.Equal("`[[size:Header]]` and ``[[size:Header]] ` x`` and [[size:Header]] but 7\n```\n[[size:Header]]\n```\n", Body(Doc(One(text))));
    }

    [Fact]
    public void ReferencesUseTheBaseOfTheTarget() =>
        Assert.Equal("0x7 0x4\n", Body(Doc(One("[[size:Header]] [[offset:Header.count]]\n"), options: new JsonObject { ["base"] = "hex" })));

    [Theory]
    [InlineData("[[size:Entry]]", "the size of Entry is not fixed (5 or more bytes)")]
    [InlineData("[[size:Entry.data]]", "the size of Entry.data is not fixed")]
    [InlineData("[[size:Entry.nope]]", "Entry has no field 'nope'")]
    [InlineData("[[size:Nope]]", "Unknown type 'Nope'")]
    [InlineData("[[offset:Entry.nope]]", "Entry has no field 'nope'")]
    [InlineData("[[offset:Header]]", "Write the field too")]
    [InlineData("[[value:Header.count]]", "Header.count has no const value")]
    [InlineData("[[value:Kind.a]]", "Kind is a enum, not a struct")]
    [InlineData("[[size: Header]]", "Not a reference")]
    [InlineData("[[size:]]", "Not a reference")]
    public void AReferenceThatCannotBeResolvedIsAnError(string reference, string message)
    {
        var output = Run(One("text\n" + reference + "\n"));
        var error = Assert.Single(output.Diagnostics, d => d.Severity == Severity.Error);
        Assert.Contains(message, error.Message);
        Assert.Equal(new SourceLocation("docs/Main.fsdoc.md", 2, 1), error.Source);
        Assert.Empty(output.Files);
        Assert.Equal(["Main.md"], output.Retained);
    }

    [Fact]
    public void AnOffsetThatDependsOnTheValueIsAnError()
    {
        var output = Run(One("[[offset:Var.tail]] [[offset:Var.data]]"), definitions: ["struct: Var\nfields:\n  - {name: size, type: u8}\n  - {name: data, type: \"bytes[size]\"}\n  - {name: tail, type: u8}\n"]);
        var error = Assert.Single(output.Diagnostics, d => d.Severity == Severity.Error);
        Assert.Contains("The offset of Var.tail is not fixed", error.Message);
    }

    [Fact]
    public void TheColumnOfAReferenceErrorIsWhereTheReferenceIs()
    {
        var output = Run(One("abc [[size:Nope]]"));
        Assert.Equal(new SourceLocation("docs/Main.fsdoc.md", 1, 5), Assert.Single(output.Diagnostics, d => d.Severity == Severity.Error).Source);
    }

    [Fact]
    public void UnknownKindsOfDoubleBracketsAreText() => Assert.Equal("[[link:Header]] [[Header]]\n", Body(Doc(One("[[link:Header]] [[Header]]\n"))));

    // ------------------------------------------------------------------ errors

    [Theory]
    [InlineData("<!-- fs:unknown -->", "Unknown directive fs:unknown (layout, include, remaining, skip, index, conventions)")]
    [InlineData("<!-- fs:layout -->", "fs:layout needs the name of a definition")]
    [InlineData("<!-- fs:layout Nope -->", "Unknown type 'Nope'")]
    [InlineData("<!-- fs:layout Header bogus=1 -->", "Unknown option 'bogus' for fs:layout")]
    [InlineData("<!-- fs:layout Header kind=struct -->", "Unknown option 'kind' for fs:layout")]
    [InlineData("<!-- fs:layout Header as=chapter -->", "The option 'as' must be one of table, entry, not 'chapter'")]
    [InlineData("<!-- fs:layout Header level=7 -->", "The option 'level' must be a number from 1 to 6, not '7'")]
    [InlineData("<!-- fs:layout Header doc=maybe -->", "The option 'doc' must be true or false")]
    [InlineData("<!-- fs:layout Header columns=name,bogus -->", "Unknown column 'bogus'")]
    [InlineData("<!-- fs:layout Header columns=name,name -->", "The column 'name' is named twice")]
    [InlineData("<!-- fs:layout Header offsets=sometimes -->", "The option 'offsets' must be one of auto, always, none, relative")]
    [InlineData("<!-- fs:remaining Header -->", "fs:remaining takes options only")]
    [InlineData("<!-- fs:remaining kind=struct,widget -->", "Unknown kind 'widget'")]
    [InlineData("<!-- fs:remaining group=planet -->", "The option 'group' must be one of none, kind")]
    [InlineData("<!-- fs:remaining group=kind level=1 -->", "group=kind needs a level of at least 2")]
    [InlineData("<!-- fs:skip -->", "fs:skip needs names or globs")]
    [InlineData("<!-- fs:skip A as=entry -->", "fs:skip takes names and globs, no options")]
    [InlineData("<!-- fs:index Header -->", "fs:index takes options only")]
    [InlineData("<!-- fs:index scope=world -->", "The option 'scope' must be one of all, document")]
    [InlineData("<!-- fs:index level=2 -->", "Unknown option 'level' for fs:index")]
    [InlineData("<!-- fs:conventions now -->", "fs:conventions takes no arguments")]
    public void AWrongDirectiveIsAnErrorAtItsLine(string directive, string message)
    {
        var output = Run(One("text\n\n" + directive + "\n"));
        var error = Assert.Single(output.Diagnostics, d => d.Severity == Severity.Error);
        Assert.Contains(message, error.Message);
        Assert.Equal(new SourceLocation("docs/Main.fsdoc.md", 3, 1), error.Source);
        Assert.StartsWith("docs/Main.fsdoc.md:3:1: error: ", error.ToString());
    }

    [Theory]
    [InlineData("<!-- fs:layout Header as=entry level=6 cases=expand -->")]
    [InlineData("<!-- fs:layout Header as=entry level=6 -->\n<!-- fs:include _x.md shift=1 -->")]
    public void AHeadingBeyondLevelSixIsAnError(string template)
    {
        var output = Run(new() { ["docs/Main.fsdoc.md"] = template, ["docs/_x.md"] = "<!-- fs:layout Header as=entry level=6 -->" });
        Assert.Contains("the highest is 6", Assert.Single(DocKit.Errors(output)));
    }

    [Fact]
    public void ShiftMovesTheGeneratedHeadingsOfAnIncludeToo()
    {
        var content = Doc(new()
        {
            ["docs/Main.fsdoc.md"] = "# T\n<!-- fs:include _x.md shift=2 -->",
            ["docs/_x.md"] = "# Part\n<!-- fs:layout Header as=entry level=2 -->\n<!-- fs:remaining group=kind level=3 kind=enum -->",
        });
        Assert.Equal(["# T", "### Part", "#### Header<a id=\"fs-Header\"></a>", "#### Enums", "##### Kind<a id=\"fs-Kind\"></a>"], Headings(content));
    }

    [Fact]
    public void TitlesReplaceNamesInHeadingsWhenAsked()
    {
        var definitions = new[] { "struct: Header\ntitle: The <header>\nfields:\n  - {name: a, type: u8, title: First}\n" };
        var content = Doc(One("<!-- fs:layout Header as=entry -->"), options: new JsonObject { ["names"] = "title" }, definitions: definitions);
        Assert.Contains("### The &lt;header&gt;<a id=\"fs-Header\"></a>", content);
        Assert.Contains("| 1 | First | `u8` |", content);
        Assert.Contains("### Header<a id=\"fs-Header\"></a>", Doc(One("<!-- fs:layout Header as=entry -->"), definitions: definitions));
    }

    [Fact]
    public void ABrokenDocumentIsRetainedAndTheOthersAreStillMade()
    {
        var output = Run(new()
        {
            ["docs/Bad.fsdoc.md"] = "<!-- fs:layout Nope -->",
            ["docs/Good.fsdoc.md"] = "<!-- fs:layout Header -->",
        });
        Assert.Equal(["Good.md"], output.Files.Select(f => f.Path));
        Assert.Equal(["Bad.md"], output.Retained);
    }

    [Fact]
    public void AllErrorsOfADocumentAreReported()
    {
        var output = Run(One("<!-- fs:layout Nope -->\n<!-- fs:unknown -->\n[[size:Nope]]\n"));
        Assert.Equal([1, 2, 3], output.Diagnostics.Where(d => d.Severity == Severity.Error).Select(d => d.Source!.Line));
    }

    [Fact]
    public void AnErrorInAnIncludeIsReportedWhereItIs()
    {
        var output = Run(new() { ["docs/Main.fsdoc.md"] = "a\n<!-- fs:include _x.md -->", ["docs/_x.md"] = "b\nc\n<!-- fs:layout Nope -->" });
        Assert.Equal(new SourceLocation("docs/_x.md", 3, 1), Assert.Single(output.Diagnostics, d => d.Severity == Severity.Error).Source);
    }

    [Fact]
    public void ATemplateCannotStartWithTheMarker()
    {
        var output = Run(One("<!-- format-studio:generated from elsewhere -->\ntext"));
        Assert.Contains("can't start with the marker", Assert.Single(output.Diagnostics, d => d.Severity == Severity.Error).Message);
        Assert.Empty(output.Files);
    }

    // ------------------------------------------------------------------ templates and output paths

    [Fact]
    public void PartialsAreNotDocumentsAndSubfoldersAreKept()
    {
        var output = Run(new()
        {
            ["docs/_part.md"] = "part",
            ["docs/Main.fsdoc.md"] = "<!-- fs:include _part.md -->",
            ["docs/guide/Intro.fsdoc.md"] = "intro",
            ["docs/Readme.md"] = "not a template",
        });
        Assert.Equal(["Main.md", "guide/Intro.md"], output.Files.Select(f => f.Path));
    }

    [Fact]
    public void SourcesCanBeChanged()
    {
        var kit = Kit(new() { ["manual/Main.fsdoc.md"] = "a", ["docs/Other.fsdoc.md"] = "b", ["x/y/Z.md"] = "c" });
        var output = kit.Generate(new JsonObject { ["sources"] = new JsonArray("manual/*.fsdoc.md", "x/**/*.md", "!x/**/Z.md") });
        Assert.Equal(["Main.md"], output.Files.Select(f => f.Path));
        output = kit.Generate(new JsonObject { ["sources"] = "x/y/Z.md" });
        Assert.Equal(["Z.md"], output.Files.Select(f => f.Path));
        Assert.Empty(DocKit.Errors(output));
    }

    [Theory]
    [InlineData("../elsewhere/*.md")]
    [InlineData("/etc/*.md")]
    [InlineData("C:/x/*.md")]
    public void SourcesOutsideTheProjectAreErrors(string pattern)
    {
        var output = Kit(One("a")).Generate(new JsonObject { ["sources"] = new JsonArray(pattern) });
        Assert.Contains("is not inside the project folder", Assert.Single(DocKit.Errors(output)));
    }

    [Fact]
    public void TheOrderOfTheSourcesDoesNotMatter()
    {
        var kit = Kit(new() { ["a/One.fsdoc.md"] = "<!-- fs:layout Header -->", ["b/Two.fsdoc.md"] = "<!-- fs:remaining -->" });
        var first = kit.Generate(new JsonObject { ["sources"] = new JsonArray("a/*.md", "b/*.md") });
        var second = kit.Generate(new JsonObject { ["sources"] = new JsonArray("b/*.md", "a/*.md") });
        Assert.Equal(first.Files.Select(f => (f.Path, f.Content)), second.Files.Select(f => (f.Path, f.Content)));
        Assert.Equal(["One.md", "Two.md"], first.Files.Select(f => f.Path));
    }

    [Fact]
    public void TwoTemplatesForOneDocumentAreAnErrorAndRetainIt()
    {
        var kit = Kit(new() { ["a/Same.fsdoc.md"] = "a", ["b/Same.fsdoc.md"] = "b" });
        var output = kit.Generate(new JsonObject { ["sources"] = new JsonArray("a/*.md", "b/*.md") });
        Assert.Equal(2, DocKit.Errors(output).Count());
        Assert.All(DocKit.Errors(output), e => Assert.Contains("make the same document Same.md", e));
        Assert.Equal(["Same.md"], output.Retained);
        Assert.Empty(output.Files);
    }

    [Fact]
    public void TwoDocumentsWhoseNamesDifferOnlyInCaseAreOneDocumentOnAFileSystemThatIgnoresCase()
    {
        var kit = Kit(new() { ["a/Same.fsdoc.md"] = "a", ["b/same.fsdoc.md"] = "b" });
        var output = kit.Generate(new JsonObject { ["sources"] = new JsonArray("a/*.md", "b/*.md") });
        Assert.Equal(2, DocKit.Errors(output).Count());
        Assert.Empty(output.Files);
    }

    // ------------------------------------------------------------------ no templates

    [Fact]
    public void WithoutTemplatesThereIsAReferenceOfEverything()
    {
        var output = Run([]);
        Assert.Empty(output.Diagnostics);
        var content = DocKit.Content(output, "Reference.md");
        Assert.StartsWith("<!-- format-studio:generated without a template.", content);
        Assert.Contains("\n# kit\n\nA kit for tests.\n\n- [`Block`](#fs-Block) - A block address.\n", content);
        Assert.Equal(["## Structs", "## Enums", "## Aliases"], Headings(content).Where(h => h.StartsWith("## ")));
        Assert.Equal(["Reference.md"], output.Files.Select(f => f.Path));
    }

    [Fact]
    public void WithoutTemplatesAndDefinitionsThereIsNothing() => Assert.Empty(new DocKit([]).Generate().Files);

    [Fact]
    public void AnInMemoryProjectMakesNoFilesButHasFragments()
    {
        var project = Layout.LayoutKit.Project(DocKit.Header, DocKit.Kind);
        var output = new MarkdownGenerator().Generate(project, [], new HashSet<string>());
        Assert.Empty(output.Files);
        Assert.Empty(output.Diagnostics);
        Assert.StartsWith("### Header<a id=\"fs-Header\"></a>\n\nThe header. It starts the file.\n", output.Fragments["Header"]);
        Assert.EndsWith("\n", output.Fragments["Kind"]);
    }

    [Fact]
    public void EveryDefinitionHasAFragmentForShowEvenWhenTemplatesSkipIt()
    {
        var output = Run(One("<!-- fs:skip Kind -->"));
        Assert.Contains("| Value | Name | Notes |", output.Fragments["Kind"]);
        Assert.Contains("Alias of `u40`", output.Fragments["Block"]);
        Assert.Contains("| Size | Name | Type | Notes |", output.Fragments["Entry"]);
        Assert.Equal(output.Fragments["Entry"], output.CodeOf("Entry"));
    }

    // ------------------------------------------------------------------ unplaced definitions

    [Fact]
    public void DefinitionsInNoDocumentAreOneWarning()
    {
        var output = Run(One("<!-- fs:layout Header -->"));
        var warning = Assert.Single(output.Diagnostics, d => d.Severity == Severity.Warning);
        Assert.Equal("4 definitions are in no document: Block, Entry, Kind, Pair", warning.Message);
    }

    [Fact]
    public void ASingleOneIsNamedInTheSingular()
    {
        var output = Run(One("<!-- fs:layout Header Entry Kind Pair -->"));
        Assert.Equal("1 definition is in no document: Block", Assert.Single(output.Diagnostics, d => d.Severity == Severity.Warning).Message);
    }

    [Fact]
    public void OnlyTwentyNamesAreListed()
    {
        var definitions = Enumerable.Range(0, 25).Select(i => $"struct: S{i:00}\nfields:\n  - {{name: a, type: u8}}\n").ToArray();
        var output = Run(One("text"), definitions: definitions);
        var message = Assert.Single(output.Diagnostics, d => d.Severity == Severity.Warning).Message;
        Assert.StartsWith("25 definitions are in no document: S00, S01", message);
        Assert.EndsWith("S19 and 5 more", message);
    }

    [Fact]
    public void CompleteMakesItAnError()
    {
        var output = Run(One("<!-- fs:layout Header -->"), new JsonObject { ["complete"] = true });
        Assert.Equal("error: 4 definitions are in no document: Block, Entry, Kind, Pair", Assert.Single(DocKit.Errors(output)));
        Assert.Single(output.Files);
    }

    // ------------------------------------------------------------------ determinism

    private static string Everything(GeneratedOutput output) =>
        string.Join("\n=====\n", output.Files.Select(f => f.Path + "\n" + f.Content)) + "\n#####\n" + string.Join("\n", output.Diagnostics);

    private static Dictionary<string, string> Rich() => new()
    {
        ["docs/A.fsdoc.md"] = "# A\n\n<!-- fs:conventions -->\n\n<!-- fs:layout Pair Header -->\n\n<!-- fs:include _p.md shift=1 -->\n\nSize [[size:Header]].\n\n<!-- fs:index -->\n",
        ["docs/B.fsdoc.md"] = "# B\n\n<!-- fs:remaining group=kind level=3 -->\n",
        ["docs/_p.md"] = "# Partial\n\n<!-- fs:layout Kind as=entry level=2 -->\n",
    };

    [Fact]
    public void TheSameInputGivesTheSameOutputEveryTime()
    {
        var kit = Kit(Rich());
        Assert.Equal(Everything(kit.Generate()), Everything(kit.Generate()));
    }

    [Theory]
    [InlineData("de-DE")]
    [InlineData("fr-FR")]
    [InlineData("tr-TR")]
    [InlineData("ar-SA")]
    public void TheCultureDoesNotMatter(string culture)
    {
        var kit = Kit(Rich());
        var expected = Everything(kit.Generate());
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = new CultureInfo(culture);
            Assert.Equal(expected, Everything(kit.Generate()));
        }
        finally
        {
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = previous;
        }
    }

    [Fact]
    public void CrLfInTemplatesAndDefinitionsGivesTheSameDocuments()
    {
        var plain = Everything(Kit(Rich()).Generate());
        var templates = Rich().ToDictionary(t => t.Key, t => t.Value.Replace("\n", "\r\n"));
        var definitions = new[] { DocKit.Header, DocKit.Entry, DocKit.Kind, DocKit.Pair, DocKit.Block }.Select(d => d.Replace("\n", "\r\n")).ToArray();
        Assert.Equal(plain, Everything(Kit(templates, definitions).Generate()));
    }

    [Fact]
    public void TheDocumentsAreAsciiWhereTheTextIsGenerated()
    {
        var content = Doc(One("<!-- fs:layout Pair Entry Header Kind Block -->\n<!-- fs:conventions -->\n<!-- fs:index -->"));
        Assert.All(content, c => Assert.True(c < 128, $"non-ASCII character {(int)c}"));
        Assert.DoesNotContain("\t", content);
        Assert.All(content.Split('\n'), line => Assert.Equal(line.TrimEnd(), line));
    }

    [Fact]
    public void WritingTwiceChangesNothing()
    {
        var kit = Kit(Rich());
        var project = kit.Load();
        var target = DocKit.Target();
        var first = CodeGeneration.Write(project, target, CodeGeneration.Generate(project, target));
        Assert.Equal(2, first.Written.Count);
        var second = CodeGeneration.Write(project, target, CodeGeneration.Generate(project, target));
        Assert.Empty(second.Written);
        Assert.Equal(2, second.Unchanged);
        Assert.Empty(CodeGeneration.Differences(project, target, CodeGeneration.Generate(project, target)));
    }
}
