using FormatStudio.Cli;

namespace FormatStudio.Tests.Docs;

[CollectionDefinition("Console", DisableParallelization = true)]
public sealed class ConsoleCollection;

/// <summary>The <c>docs</c> command of the CLI, and <c>generate</c> and <c>show</c> for the markdown generator.</summary>
[Collection("Console")]
public class DocsCommandTests
{
    private const string OddStruct = "struct: Odd\nparams: {x: Kind}\nfields:\n  - {name: a, type: u8}\n";

    private const string Target = "codegen:\n  - name: docs\n    generator: markdown\n    output: out\n";

    private static readonly Dictionary<string, string> Templates = new()
    {
        ["docs/A.fsdoc.md"] = "# A\n\n<!-- fs:layout Header -->\n",
        ["docs/B.fsdoc.md"] = "# B\n\n<!-- fs:remaining -->\n",
    };

    private static DocKit Kit(string settings = Target) => new([DocKit.Header, DocKit.Entry, DocKit.Kind, DocKit.Pair, DocKit.Block], Templates, settings);

    private static (int Exit, string Out, string Err) Run(Func<string[], int> command, DocKit kit, params string[] args)
    {
        var (output, error) = (Console.Out, Console.Error);
        using var written = new StringWriter();
        using var failed = new StringWriter();
        Console.SetOut(written);
        Console.SetError(failed);
        try
        {
            return (command([.. args, "--project", kit.Directory]), written.ToString(), failed.ToString());
        }
        finally
        {
            Console.SetOut(output);
            Console.SetError(error);
        }
    }

    private static (int Exit, string Out, string Err) Docs(DocKit kit, params string[] args) => Run(Commands.Docs, kit, args);

    [Fact]
    public void DocsWritesTheDocumentsAndCheckSaysTheyAreUpToDate()
    {
        var kit = Kit();
        var written = Docs(kit);
        Assert.Equal(0, written.Exit);
        Assert.Contains("docs: 2 files in", written.Out);
        Assert.Contains("2 written, 0 unchanged, 0 deleted.", written.Out);
        Assert.Contains("fs-Header", kit.Text("out", "A.md"));

        var check = Docs(kit, "--check");
        Assert.Equal((0, "docs: up to date.\n"), (check.Exit, check.Out.ReplaceLineEndings("\n")));
    }

    [Fact]
    public void CheckFailsForAnEditedMissingOrStaleDocument()
    {
        var kit = Kit();
        Docs(kit);
        File.AppendAllText(Path.Combine(kit.Directory, "out", "A.md"), "hand edit\n");
        File.Delete(Path.Combine(kit.Directory, "out", "B.md"));
        File.Copy(Path.Combine(kit.Directory, "out", "A.md"), Path.Combine(kit.Directory, "out", "Old.md"));
        var check = Docs(kit, "--check");
        Assert.Equal(1, check.Exit);
        Assert.Contains("3 files are not up to date.", check.Out);
        Assert.Contains("differs: ", check.Err);
        Assert.Contains("missing: ", check.Err);
        Assert.Contains("no longer generated: ", check.Err);
        Assert.Contains("hand edit", File.ReadAllText(Path.Combine(kit.Directory, "out", "A.md")));
    }

    [Fact]
    public void DryRunWritesNothing()
    {
        var kit = Kit();
        var run = Docs(kit, "--dry-run");
        Assert.Equal((0, "docs: 2 files (dry run).\n"), (run.Exit, run.Out.ReplaceLineEndings("\n")));
        Assert.False(Directory.Exists(Path.Combine(kit.Directory, "out")));
    }

    [Fact]
    public void NoCleanKeepsStaleDocuments()
    {
        var kit = Kit();
        Docs(kit);
        File.Delete(Path.Combine(kit.Directory, "docs", "B.fsdoc.md"));
        Assert.Equal(0, Docs(kit, "--no-clean").Exit);
        Assert.True(File.Exists(Path.Combine(kit.Directory, "out", "B.md")));
        Assert.Contains("1 deleted", Docs(kit).Out);
        Assert.False(File.Exists(Path.Combine(kit.Directory, "out", "B.md")));
    }

    [Fact]
    public void ABrokenTemplateFailsAndKeepsTheLastDocument()
    {
        var kit = Kit();
        Docs(kit);
        var good = kit.Text("out", "A.md");
        kit.Write("docs/A.fsdoc.md", "# A\n\n<!-- fs:layout Nope -->\n");
        var run = Docs(kit);
        Assert.Equal(1, run.Exit);
        Assert.Contains("docs/A.fsdoc.md:3:1: error: Unknown type 'Nope'", run.Err);
        Assert.Equal(good, kit.Text("out", "A.md"));
        var check = Docs(kit, "--check");
        Assert.Equal(1, check.Exit);
        Assert.Contains("docs: has errors.", check.Out);
    }

    [Fact]
    public void AHandWrittenFileInTheWayIsRefused()
    {
        var kit = Kit();
        kit.Write("out/A.md", "mine\n");
        var run = Docs(kit);
        Assert.Equal(1, run.Exit);
        Assert.Contains("refused to overwrite", run.Err);
        Assert.Equal("mine\n", kit.Text("out", "A.md"));
    }

    [Fact]
    public void WithoutATargetItSaysWhatToAdd()
    {
        var kit = Kit("");
        var error = Assert.Throws<UsageException>(() => Docs(kit));
        Assert.Contains("No documentation target. Add one to the project file", error.Message);
        Assert.Contains("generator: markdown", error.Message);
    }

    [Fact]
    public void ATargetCanBeChosenByName()
    {
        var kit = Kit(Target + "  - name: other\n    generator: markdown\n    output: out2\n");
        Assert.Equal(0, Docs(kit, "other").Exit);
        Assert.False(Directory.Exists(Path.Combine(kit.Directory, "out")));
        Assert.True(File.Exists(Path.Combine(kit.Directory, "out2", "A.md")));
        Assert.Contains("No documentation target 'java'", Assert.Throws<UsageException>(() => Docs(kit, "java")).Message);
    }

    [Fact]
    public void OnlyMarkdownTargetsAreRun()
    {
        var kit = Kit(Target + "  - name: cs\n    generator: csharp\n    output: gen\n");
        var run = Docs(kit);
        Assert.Single(run.Out.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
        Assert.False(Directory.Exists(Path.Combine(kit.Directory, "gen")));
    }

    [Fact]
    public void GenerateRunsTheDocumentsToo()
    {
        var kit = Kit();
        var run = Run(Commands.Generate, kit);
        Assert.Equal(0, run.Exit);
        Assert.True(File.Exists(Path.Combine(kit.Directory, "out", "A.md")));
        Assert.Equal((0, "docs: up to date.\n"), (Run(Commands.Generate, kit, "--check") is var check ? check.Exit : 0, check.Out.ReplaceLineEndings("\n")));
    }

    [Fact]
    public void ListShowsDocumentsPlacementsAndWhatIsLeftOver()
    {
        var kit = Kit();
        kit.Write("docs/A.fsdoc.md", "# A\n\n<!-- fs:layout Header -->\n<!-- fs:skip Block -->\n");
        kit.Write("docs/B.fsdoc.md", "<!-- fs:layout Entry -->\n");
        var run = Docs(kit, "list");
        Assert.Equal(0, run.Exit);
        var lines = run.Out.ReplaceLineEndings("\n").Split('\n');
        Assert.Equal("docs: 2 documents in out", lines[0]);
        Assert.Equal("  A.md  <- docs/A.fsdoc.md", lines[1]);
        Assert.Equal("    1 definition: Header", lines[2]);
        Assert.Equal("  B.md  <- docs/B.fsdoc.md", lines[3]);
        Assert.Equal("  not in any document: Kind, Pair", lines[5]);
        Assert.Contains("warning: 2 definitions are in no document: Kind, Pair", run.Err);
    }

    [Fact]
    public void ListCountsADefinitionPlacedTwiceOnce()
    {
        var kit = Kit();
        kit.Write("docs/A.fsdoc.md", "<!-- fs:layout Header -->\n\n<!-- fs:layout Header -->\n");
        kit.Write("docs/B.fsdoc.md", "<!-- fs:layout Kind Entry Kind -->\n");
        var lines = Docs(kit, "list").Out.ReplaceLineEndings("\n").Split('\n');
        Assert.Equal("    1 definition: Header", lines[2]);
        Assert.Equal("    2 definitions: Kind, Entry", lines[4]);
    }

    [Fact]
    public void ListSaysOneDocumentInTheSingular()
    {
        var kit = new DocKit([DocKit.Header], new Dictionary<string, string> { ["docs/A.fsdoc.md"] = "<!-- fs:layout Header -->\n" }, Target);
        Assert.StartsWith("docs: 1 document in out", Docs(kit, "list").Out);
    }

    [Fact]
    public void ListMarksABrokenDocument()
    {
        var kit = Kit();
        kit.Write("docs/A.fsdoc.md", "<!-- fs:nonsense -->\n");
        var run = Docs(kit, "list");
        Assert.Equal(1, run.Exit);
        Assert.Contains("A.md  <- docs/A.fsdoc.md  (errors: not generated)", run.Out);
    }

    [Fact]
    public void ListNeedsATargetAndTakesNoCheck()
    {
        Assert.Throws<UsageException>(() => Docs(Kit(""), "list"));
        Assert.Contains("takes no --check", Assert.Throws<UsageException>(() => Docs(Kit(), "list", "--check")).Message);
        Assert.Contains("belong to docs verify", Assert.Throws<UsageException>(() => Docs(Kit(), "--seed", "2")).Message);
    }

    [Fact]
    public void VerifyChecksTheTablesAgainstTheSimulator()
    {
        var kit = Kit("");
        var run = Docs(kit, "verify", "Header", "Entry", "--iterations", "5");
        Assert.Equal(0, run.Exit);
        Assert.Contains("2 definitions checked, 0 skipped, 0 failures.", run.Out);
    }

    [Fact]
    public void TheSummaryOfVerifySaysOneInTheSingular()
    {
        var run = Docs(Kit(""), "verify", "Header", "--iterations", "5");
        Assert.Equal(0, run.Exit);
        Assert.Contains("1 definition checked, 0 skipped, 0 failures.", run.Out);
    }

    [Theory]
    [InlineData("Nope", "Unknown type 'Nope'")]
    [InlineData("Kind", "Kind is an enum, not a struct")]
    [InlineData("Block", "Block is an alias, not a struct")]
    public void VerifyWithANameThatIsNoStructIsAUsageError(string name, string message)
    {
        var kit = Kit("");
        Assert.Contains(message, Assert.Throws<UsageException>(() => Docs(kit, "verify", name)).Message);
        // Also when other names are fine: the typo must not pass because the rest did.
        Assert.Contains(message, Assert.Throws<UsageException>(() => Docs(kit, "verify", "Header", name)).Message);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-3")]
    public void VerifyWithFewerThanOneIterationIsAUsageError(string iterations)
    {
        var kit = Kit("");
        Assert.Contains("--iterations must be at least 1", Assert.Throws<UsageException>(() => Docs(kit, "verify", "Header", "--iterations", iterations)).Message);
        Assert.Contains("--iterations must be at least 1", Assert.Throws<UsageException>(() => Docs(kit, "verify", "--iterations", iterations)).Message);
    }

    [Fact]
    public void VerifyThatCheckedNothingFails()
    {
        // The only struct has a parameter that no random value can be made for, so it is skipped: that is no pass.
        var kit = new DocKit([DocKit.Kind, OddStruct], new Dictionary<string, string>());
        var named = Docs(kit, "verify", "Odd");
        Assert.Equal(1, named.Exit);
        Assert.Contains("0 definitions checked, 1 skipped, 0 failures.", named.Out);
        Assert.Contains("nothing was checked", named.Err);
        Assert.Equal(1, Docs(kit, "verify").Exit);
    }

    [Fact]
    public void VerifyOfAProjectWithoutStructsIsNotAnError() => Assert.Equal(0, Docs(new DocKit([DocKit.Kind]), "verify").Exit);

    [Fact]
    public void ABadOptionDoesNotDeleteTheDocuments()
    {
        var kit = Kit();
        Assert.Equal(0, Docs(kit).Exit);
        kit.Write("kit.fstudio.yaml", File.ReadAllText(Path.Combine(kit.Directory, "kit.fstudio.yaml")).Replace("output: out\n", "output: out\n    options: {columns: ofset}\n"));
        var run = Docs(kit);
        Assert.Equal(1, run.Exit);
        Assert.Contains("Unknown column 'ofset'", run.Err);
        Assert.Contains("0 deleted", run.Out);
        Assert.True(File.Exists(Path.Combine(kit.Directory, "out", "A.md")));
        Assert.True(File.Exists(Path.Combine(kit.Directory, "out", "B.md")));
    }

    [Fact]
    public void ABadSourceDoesNotReplaceTheDocumentsByTheBuiltInOne()
    {
        var kit = Kit();
        Assert.Equal(0, Docs(kit).Exit);
        var good = kit.Text("out", "A.md");
        kit.Write("kit.fstudio.yaml", File.ReadAllText(Path.Combine(kit.Directory, "kit.fstudio.yaml")).Replace("output: out\n", "output: out\n    options: {sources: [\"../docs/**/*.fsdoc.md\"]}\n"));
        var run = Docs(kit);
        Assert.Equal(1, run.Exit);
        Assert.Contains("is not inside the project folder", run.Err);
        Assert.Contains("0 deleted", run.Out);
        Assert.Equal(good, kit.Text("out", "A.md"));
        Assert.False(File.Exists(Path.Combine(kit.Directory, "out", "Reference.md")));
        Assert.Contains("docs: has errors.", Docs(kit, "--check").Out);
    }

    [Fact]
    public void VerifyOnTheFixtureProjectPasses()
    {
        var (output, error) = (Console.Out, Console.Error);
        using var written = new StringWriter();
        Console.SetOut(written);
        Console.SetError(new StringWriter());
        try
        {
            Assert.Equal(0, Commands.Docs(["verify", "--iterations", "3", "--project", TestPaths.Docs]));
        }
        finally
        {
            Console.SetOut(output);
            Console.SetError(error);
        }

        Assert.Contains("0 failures.", written.ToString());
    }

    [Fact]
    public void ShowPrintsTheBlockOfADefinitionWithOrWithoutATarget()
    {
        var kit = Kit("");
        var run = Run(Commands.Show, kit, "Header", "--target", "markdown");
        Assert.Equal(0, run.Exit);
        Assert.StartsWith("### Header<a id=\"fs-Header\"></a>\n\nThe header. It starts the file.\n\nSize: 7 bytes.", run.Out.ReplaceLineEndings("\n"));
        Assert.Equal(run.Out, Run(Commands.Show, Kit(), "Header", "--target", "docs").Out);
    }

    [Fact]
    public void TheUsageAndTheGeneratorListMentionDocs()
    {
        var kit = Kit();
        var run = Run(Commands.Generators, kit);
        Assert.Contains("markdown         Markdown (documentation) (default output: generated/docs)", run.Out);
        Assert.Contains("complete", run.Out);
    }
}
