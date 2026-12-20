using System.Text.Json.Nodes;
using FormatStudio.Codegen;
using FormatStudio.Model;

namespace FormatStudio.Tests.Docs;

/// <summary>
/// A document with errors is not written, so it must not take anything from the others: not the definitions that <c>remaining</c> would
/// give them, not a claim by <c>layout</c> or <c>skip</c>, and no link goes to it. The others are made as if it was not there.
/// </summary>
public class DocComposerBrokenDocumentTests
{
    private static DocKit Kit(Dictionary<string, string> templates) =>
        new([DocKit.Header, DocKit.Entry, DocKit.Kind, DocKit.Pair, DocKit.Block], templates);

    private static string[] Anchors(string text) => text.Split('\n').Where(l => l.StartsWith("### ", StringComparison.Ordinal)).ToArray();

    private static WriteSummary Write(DocKit kit)
    {
        var project = kit.Load();
        var target = DocKit.Target();
        return CodeGeneration.Write(project, target, CodeGeneration.Generate(project, target));
    }

    private static readonly string[] AllNames = ["Block", "Entry", "Header", "Kind", "Pair"];

    private static void AssertEntriesOf(string text, params string[] names) =>
        Assert.Equal(names.Select(n => $"### {n}<a id=\"fs-{n}\"></a>"), Anchors(text));

    [Fact]
    public void ABrokenDocumentThatIsFirstDoesNotTakeTheDefinitionsOfRemaining()
    {
        // A comes before D, so its remaining took everything, and D was written without the entries.
        var kit = Kit(new()
        {
            ["docs/A.fsdoc.md"] = "# A\n\n<!-- fs:remaining -->\n\n<!-- fs:layout Nope -->\n",
            ["docs/D.fsdoc.md"] = "# D\n\n<!-- fs:remaining -->\n",
        });
        var output = kit.Generate();
        var error = Assert.Single(DocKit.Errors(output));
        Assert.Contains("A.fsdoc.md:5:1: error: Unknown type 'Nope'", error);
        Assert.Equal(["A.md"], output.Retained);
        AssertEntriesOf(DocKit.Content(output, "D.md"), AllNames);
        Assert.DoesNotContain(output.Diagnostics, d => d.Message.Contains("matches no definition") || d.Message.Contains("in no document"));
    }

    [Fact]
    public void TheEntriesOfTheOtherDocumentsAreTheSameAsWithoutTheBrokenOne()
    {
        var good = new Dictionary<string, string> { ["docs/D.fsdoc.md"] = "# D\n\n<!-- fs:remaining -->\n" };
        var withBroken = new Dictionary<string, string>(good)
        {
            ["docs/A.fsdoc.md"] = "<!-- fs:remaining -->\n<!-- fs:layout Nope -->\n",
            ["docs/B.fsdoc.md"] = "<!-- fs:layout Header -->\n<!-- fs:skip Entry -->\n[[size:Nope]]\n",
        };
        var alone = DocKit.Content(Kit(good).Generate(), "D.md");
        var output = Kit(withBroken).Generate();
        Assert.Equal(alone, DocKit.Content(output, "D.md"));
        Assert.Equal(["A.md", "B.md"], output.Retained.Order());
        Assert.Equal(2, DocKit.Errors(output).Count());
    }

    [Fact]
    public void ABrokenDocumentDoesNotClaimDefinitionsWithLayoutOrSkip()
    {
        var kit = Kit(new()
        {
            ["docs/A.fsdoc.md"] = "<!-- fs:layout Header Kind -->\n<!-- fs:skip Entry -->\n<!-- fs:index kind=bogus -->\n",
            ["docs/B.fsdoc.md"] = "<!-- fs:remaining -->\n",
        });
        var output = kit.Generate();
        Assert.Equal(["A.md"], output.Retained);
        // Header, Kind and Entry are in B: A never was written.
        AssertEntriesOf(DocKit.Content(output, "B.md"), AllNames);
    }

    [Fact]
    public void AnErrorFoundWhileRenderingBreaksTheDocumentAsWell()
    {
        var kit = Kit(new()
        {
            ["docs/A.fsdoc.md"] = "<!-- fs:layout Header -->\n\nSize: [[size:Entry]].\n",
            ["docs/B.fsdoc.md"] = "<!-- fs:remaining -->\n",
        });
        var output = kit.Generate();
        Assert.Contains("A.fsdoc.md:3:", Assert.Single(DocKit.Errors(output)));
        Assert.Equal(["A.md"], output.Retained);
        AssertEntriesOf(DocKit.Content(output, "B.md"), AllNames);
    }

    [Fact]
    public void ABrokenIncludeBreaksTheDocumentThatUsesIt()
    {
        var kit = Kit(new()
        {
            ["docs/_part.md"] = "<!-- fs:layout Missing -->\n",
            ["docs/A.fsdoc.md"] = "<!-- fs:remaining -->\n<!-- fs:include _part.md -->\n",
            ["docs/B.fsdoc.md"] = "<!-- fs:remaining -->\n",
        });
        var output = kit.Generate();
        Assert.Contains("_part.md:1:1", Assert.Single(DocKit.Errors(output)));
        Assert.Equal(["A.md"], output.Retained);
        AssertEntriesOf(DocKit.Content(output, "B.md"), AllNames);
    }

    [Fact]
    public void ATemplateWithALexerErrorTakesNothingEither()
    {
        var kit = Kit(new()
        {
            ["docs/A.fsdoc.md"] = "<!-- fs:remaining -->\n<!-- fs:bogus -->\n",
            ["docs/B.fsdoc.md"] = "<!-- fs:remaining -->\n",
        });
        var output = kit.Generate();
        Assert.Equal(["A.md"], output.Retained);
        AssertEntriesOf(DocKit.Content(output, "B.md"), AllNames);
    }

    [Fact]
    public void NothingLinksToABrokenDocumentAndTheIndexDoesNotListItsDefinitions()
    {
        var kit = Kit(new()
        {
            ["docs/A.fsdoc.md"] = "<!-- fs:layout Header -->\n<!-- fs:layout Nope -->\n",
            ["docs/B.fsdoc.md"] = "<!-- fs:index -->\n\n<!-- fs:layout Pair Kind -->\n",
        });
        var b = DocKit.Content(kit.Generate(), "B.md");
        Assert.DoesNotContain("A.md", b);
        // Header is in no written document now, so it is no link and not in the index.
        Assert.DoesNotContain("[`Header`]", b);
        Assert.Contains("[`Pair`](#fs-Pair)", b);
    }

    [Fact]
    public void WhenEveryDocumentIsBrokenNoDefinitionIsReportedAsUnplacedOnTop()
    {
        var kit = Kit(new()
        {
            ["docs/A.fsdoc.md"] = "<!-- fs:remaining -->\n<!-- fs:layout Nope -->\n",
            ["docs/B.fsdoc.md"] = "<!-- fs:remaining -->\n<!-- fs:layout Nada -->\n",
        });
        var output = kit.Generate();
        Assert.Empty(output.Files);
        Assert.Equal(["A.md", "B.md"], output.Retained.Order());
        Assert.Equal(2, DocKit.Errors(output).Count());
        Assert.DoesNotContain(output.Diagnostics, d => d.Message.Contains("in no document"));
    }

    [Fact]
    public void ADefinitionOnlyABrokenDocumentHadIsUnplacedAndSaid()
    {
        var kit = Kit(new()
        {
            ["docs/A.fsdoc.md"] = "<!-- fs:layout Header -->\n<!-- fs:layout Nope -->\n",
            ["docs/B.fsdoc.md"] = "<!-- fs:layout Pair -->\n",
        });
        var warning = Assert.Single(kit.Generate().Diagnostics, d => d.Message.Contains("in no document"));
        Assert.Equal(Severity.Warning, warning.Severity);
        Assert.Contains("Block, Entry, Header, Kind", warning.Message);
    }

    [Fact]
    public void AGoodDocumentIsWrittenOnceAndThenLeftAlone()
    {
        var kit = Kit(new()
        {
            ["docs/A.fsdoc.md"] = "<!-- fs:remaining -->\n<!-- fs:layout Nope -->\n",
            ["docs/D.fsdoc.md"] = "<!-- fs:remaining -->\n",
        });
        Assert.Equal(["D.md"], Write(kit).Written.Select(Path.GetFileName));
        var again = Write(kit);
        Assert.Empty(again.Written);
        Assert.Empty(again.Deleted);
        // D.md, written when A was fine, is not changed by an A that is broken now: it was the same before.
        AssertEntriesOf(kit.Text("out", "D.md"), AllNames);
    }

    [Fact]
    public void FixingTheBrokenDocumentGivesItsDefinitionsBackToIt()
    {
        var kit = Kit(new()
        {
            ["docs/A.fsdoc.md"] = "<!-- fs:remaining kind=struct -->\n<!-- fs:layout Nope -->\n",
            ["docs/D.fsdoc.md"] = "<!-- fs:remaining -->\n",
        });
        Write(kit);
        Assert.Equal(5, Anchors(kit.Text("out", "D.md")).Length);
        kit.Write("docs/A.fsdoc.md", "<!-- fs:remaining kind=struct -->\n");
        var summary = Write(kit);
        Assert.Equal(["A.md", "D.md"], summary.Written.Select(Path.GetFileName).Order());
        AssertEntriesOf(kit.Text("out", "A.md"), "Entry", "Header", "Pair");
        AssertEntriesOf(kit.Text("out", "D.md"), "Block", "Kind");
    }

    [Fact]
    public void AnOutputFolderThatHoldsTheTemplatesLosesNothing()
    {
        // docs/ is the output folder too: the documents are written next to the templates, which have no marker, so nothing is replaced or deleted.
        var kit = Kit(new()
        {
            ["docs/Overview.fsdoc.md"] = "# Overview\n\n<!-- fs:remaining -->\n",
            ["docs/_part.md"] = "Part.\n",
        });
        var project = kit.Load();
        var target = DocKit.Target(output: "docs");
        var summary = CodeGeneration.Write(project, target, CodeGeneration.Generate(project, target));
        Assert.Equal(["Overview.md"], summary.Written.Select(Path.GetFileName));
        Assert.Empty(summary.Deleted);
        Assert.Empty(summary.Refused);
        Assert.Equal("Part.\n", kit.Text("docs", "_part.md"));
        Assert.StartsWith("# Overview", kit.Text("docs", "Overview.fsdoc.md"));
        Assert.Empty(CodeGeneration.Differences(project, target, CodeGeneration.Generate(project, target)));
    }

    // ------------------------------------------------------------------ messages

    [Fact]
    public void AnIncludeThatLeavesTheProjectNamesThePathWithSlashesOnEverySystem()
    {
        var kit = Kit(new() { ["docs/A.fsdoc.md"] = "<!-- fs:include ../../x.md -->\n" });
        Assert.Contains("The file docs/../../x.md is outside the project folder", Assert.Single(DocKit.Errors(kit.Generate())));
    }

    [Fact]
    public void TheNotesAboutDirectivesComeInTheOrderOfTheFile()
    {
        var kit = Kit(new()
        {
            ["docs/A.fsdoc.md"] =
                "<!-- fs:remaining kind=packet -->\n<!-- fs:skip NoSuch1 -->\n<!-- fs:remaining kind=packet -->\n<!-- fs:skip NoSuch2 -->\n",
        });
        var infos = kit.Generate().Diagnostics.Where(d => d.Severity == Severity.Info).Select(d => d.Source!.Line).ToArray();
        Assert.Equal([1, 2, 3, 4], infos);
    }

    [Fact]
    public void TheNotesOfSeveralDocumentsComeFileByFile()
    {
        var kit = Kit(new()
        {
            ["docs/A.fsdoc.md"] = "<!-- fs:skip NoSuch -->\n",
            ["docs/B.fsdoc.md"] = "\n\n<!-- fs:remaining kind=packet -->\n<!-- fs:skip Other -->\n",
        });
        var infos = kit.Generate().Diagnostics.Where(d => d.Severity == Severity.Info).Select(d => $"{Path.GetFileName(d.Source!.File)}:{d.Source.Line}").ToArray();
        Assert.Equal(["A.fsdoc.md:1", "B.fsdoc.md:3", "B.fsdoc.md:4"], infos);
    }

    [Fact]
    public void ADirectiveWithAWrongOptionAndNoNameSaysEachProblemOnce()
    {
        var kit = Kit(new() { ["docs/A.fsdoc.md"] = "<!-- fs:layout Aou=3 -->\n" });
        var errors = DocKit.Errors(kit.Generate()).ToArray();
        Assert.Equal(errors.Length, errors.Distinct().Count());
        Assert.Contains(errors, e => e.Contains("Aou"));
        Assert.Contains(errors, e => e.Contains("needs the name"));
    }

    [Fact]
    public void ABadTargetOptionStillGivesNoDocumentsAtAll()
    {
        var kit = Kit(new() { ["docs/A.fsdoc.md"] = "<!-- fs:remaining -->\n" });
        var output = kit.Generate(new JsonObject { ["names"] = "nickname" });
        Assert.True(output.Incomplete);
        Assert.Empty(output.Files);
    }
}
