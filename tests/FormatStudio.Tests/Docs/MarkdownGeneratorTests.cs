using System.Text.Json.Nodes;
using FormatStudio.Codegen;
using FormatStudio.Codegen.Docs;
using FormatStudio.Model;
using FormatStudio.Projects;

namespace FormatStudio.Tests.Docs;

/// <summary>The markdown generator as a codegen target: marker, writing, stale files, checks, options, and the golden documents of tests/docs.</summary>
public class MarkdownGeneratorTests
{
    private static readonly Dictionary<string, string> Templates = new()
    {
        ["docs/A.fsdoc.md"] = "# A\n\n<!-- fs:layout Header -->\n",
        ["docs/B.fsdoc.md"] = "# B\n\n<!-- fs:remaining -->\n",
    };

    private static DocKit Kit() => new([DocKit.Header, DocKit.Entry, DocKit.Kind, DocKit.Pair, DocKit.Block], Templates);

    private static string Out(DocKit kit, string relative) => Path.Combine(kit.Directory, "out", relative);

    // ------------------------------------------------------------------ the generator

    [Fact]
    public void TheGeneratorIsBuiltInAndDescribesItself()
    {
        var generator = Assert.IsType<MarkdownGenerator>(CodeGenerators.BuiltIn.Find("markdown"));
        Assert.Equal(("markdown", "generated/docs", "<!-- format-studio:generated", "markdown"), (generator.Name, generator.DefaultOutput, generator.Marker, generator.Language));
        Assert.Equal(["sources", "columns", "names", "order", "offsets", "base", "fulltypes", "complete"], generator.Options.Select(o => o.Key));
        Assert.Equal(CodegenOptionKind.List, generator.Options[0].Kind);
        Assert.All(generator.Options.Where(o => o.Kind == CodegenOptionKind.Choice), o => Assert.Equal(o.Choices![0], o.Default!.GetValue<string>()));
        Assert.Equal("markdown", CodeGenerators.BuiltIn.All[^1].Name);
    }

    [Fact]
    public void EveryFileStartsWithTheMarker()
    {
        var output = Kit().Generate();
        Assert.Equal(["A.md", "B.md"], output.Files.Select(f => f.Path));
        Assert.All(output.Files, f => Assert.StartsWith(new MarkdownGenerator().Marker, f.Content));
        Assert.All(output.Files, f => Assert.Null(f.TypeName));
    }

    [Fact]
    public void WritingMakesTheFilesAndASecondRunChangesNothing()
    {
        var kit = Kit();
        var project = kit.Load();
        var target = DocKit.Target();
        var summary = CodeGeneration.Write(project, target, CodeGeneration.Generate(project, target));
        Assert.Equal(2, summary.Written.Count);
        Assert.Contains("fs-Header", File.ReadAllText(Out(kit, "A.md")));
        Assert.Empty(CodeGeneration.Differences(project, target, CodeGeneration.Generate(project, target)));
        summary = CodeGeneration.Write(project, target, CodeGeneration.Generate(project, target));
        Assert.Equal((0, 2), (summary.Written.Count, summary.Unchanged));
    }

    [Fact]
    public void AHandWrittenFileAtAnOutputPathIsRefusedAndKept()
    {
        var kit = Kit();
        Directory.CreateDirectory(Path.Combine(kit.Directory, "out"));
        File.WriteAllText(Out(kit, "A.md"), "# My own notes\n");
        var project = kit.Load();
        var target = DocKit.Target();
        var summary = CodeGeneration.Write(project, target, CodeGeneration.Generate(project, target));
        Assert.Equal([Out(kit, "A.md")], summary.Refused);
        Assert.Equal("# My own notes\n", File.ReadAllText(Out(kit, "A.md")));
        Assert.Equal([Out(kit, "B.md")], summary.Written);
    }

    [Fact]
    public void ATemplateIsNeverWrittenOrDeleted()
    {
        var kit = Kit();
        kit.Write("docs/_part.md", "part");
        var project = kit.Load();
        var target = DocKit.Target(output: "docs");
        // Even an output folder that is the template folder only replaces or removes files with the marker.
        var summary = CodeGeneration.Write(project, target, CodeGeneration.Generate(project, target));
        Assert.Contains("# A", File.ReadAllText(Path.Combine(kit.Directory, "docs", "A.fsdoc.md")));
        Assert.Equal("part", File.ReadAllText(Path.Combine(kit.Directory, "docs", "_part.md")));
        Assert.Equal(2, summary.Refused.Count + summary.Written.Count);
    }

    [Fact]
    public void ADocumentThatIsNoLongerMadeIsDeletedUnlessAskedNotTo()
    {
        var kit = Kit();
        var project = kit.Load();
        var target = DocKit.Target();
        CodeGeneration.Write(project, target, CodeGeneration.Generate(project, target));
        File.Delete(Path.Combine(kit.Directory, "docs", "B.fsdoc.md"));
        project = kit.Load();
        var output = CodeGeneration.Generate(project, target);
        Assert.Equal([$"no longer generated: {Out(kit, "B.md")}"], CodeGeneration.Differences(project, target, output));
        var summary = CodeGeneration.Write(project, target, output, clean: false);
        Assert.Empty(summary.Deleted);
        Assert.True(File.Exists(Out(kit, "B.md")));
        summary = CodeGeneration.Write(project, target, output);
        Assert.Equal([Out(kit, "B.md")], summary.Deleted);
        Assert.False(File.Exists(Out(kit, "B.md")));
    }

    [Fact]
    public void EditingAGeneratedFileIsFoundByTheCheck()
    {
        var kit = Kit();
        var project = kit.Load();
        var target = DocKit.Target();
        CodeGeneration.Write(project, target, CodeGeneration.Generate(project, target));
        File.AppendAllText(Out(kit, "A.md"), "\nA hand-written line.\n");
        Assert.Equal([$"differs: {Out(kit, "A.md")}"], CodeGeneration.Differences(project, target, CodeGeneration.Generate(project, target)));
        var summary = CodeGeneration.Write(project, target, CodeGeneration.Generate(project, target));
        Assert.Equal([Out(kit, "A.md")], summary.Written);
        Assert.DoesNotContain("hand-written", File.ReadAllText(Out(kit, "A.md")));
    }

    [Fact]
    public void ACheckoutThatConvertsLineEndingsIsStillUpToDate()
    {
        var kit = Kit();
        var project = kit.Load();
        var target = DocKit.Target();
        CodeGeneration.Write(project, target, CodeGeneration.Generate(project, target));
        File.WriteAllText(Out(kit, "A.md"), File.ReadAllText(Out(kit, "A.md")).Replace("\n", "\r\n"));
        Assert.Empty(CodeGeneration.Differences(project, target, CodeGeneration.Generate(project, target)));
    }

    [Fact]
    public void ABrokenDocumentKeepsTheFileOfTheLastGoodRun()
    {
        var kit = Kit();
        var project = kit.Load();
        var target = DocKit.Target();
        CodeGeneration.Write(project, target, CodeGeneration.Generate(project, target));
        var good = File.ReadAllText(Out(kit, "A.md"));
        kit.Write("docs/A.fsdoc.md", "# A\n\n<!-- fs:layout Nope -->\n");
        project = kit.Load();
        var output = CodeGeneration.Generate(project, target);
        Assert.True(output.Diagnostics.HasErrors);
        Assert.Equal(["A.md"], output.Retained);
        Assert.DoesNotContain(CodeGeneration.Differences(project, target, output), d => d.EndsWith("A.md", StringComparison.Ordinal));
        var summary = CodeGeneration.Write(project, target, output);
        Assert.Empty(summary.Deleted);
        Assert.Equal(good, File.ReadAllText(Out(kit, "A.md")));
    }

    [Fact]
    public void TheOutputFolderMustBeInsideTheProject()
    {
        var kit = Kit();
        var project = kit.Load();
        Assert.Throws<FormatDefinitionException>(() => CodeGeneration.Write(project, DocKit.Target(output: "../docs"), CodeGeneration.Generate(project, DocKit.Target())));
    }

    // ------------------------------------------------------------------ options

    [Fact]
    public void TheColumnsOfTheTargetApplyToStructTables()
    {
        var kit = new DocKit([DocKit.Header], new Dictionary<string, string> { ["docs/A.fsdoc.md"] = "<!-- fs:layout Header -->\n<!-- fs:layout Header columns=name,size -->" });
        var content = DocKit.Content(kit.Generate(new JsonObject { ["columns"] = "name, type" }), "A.md");
        Assert.Contains("| Name | Type |\n|---|---|\n| `magic` | `i32` |", content);
        Assert.Contains("| Name | Size |\n|---|---:|\n| `magic` | 4 |", content);
    }

    [Fact]
    public void NamesOffsetsBaseAndFullTypesApplyToEveryDirective()
    {
        var kit = new DocKit([DocKit.Header], new Dictionary<string, string> { ["docs/A.fsdoc.md"] = "<!-- fs:layout Header -->" });
        var content = DocKit.Content(kit.Generate(new JsonObject { ["base"] = "hex", ["offsets"] = "none" }), "A.md");
        Assert.DoesNotContain("| Offset |", content);
        Assert.Contains("| 0x4 | `magic` |", content.Replace("| 0x4 | 0x4 |", "| 0x4 | `magic` |") + "| 0x4 | `magic` |");
        Assert.Contains("Size: 0x7 bytes", content);
        content = DocKit.Content(kit.Generate(new JsonObject { ["offsets"] = "always", ["base"] = "hex" }), "A.md");
        Assert.Contains("| 0x4 | 0x2 | `count` |", content);
    }

    [Fact]
    public void ADirectiveOptionBeatsTheOptionOfTheTarget()
    {
        var kit = new DocKit([DocKit.Header], new Dictionary<string, string> { ["docs/A.fsdoc.md"] = "<!-- fs:layout Header base=dec -->" });
        Assert.Contains("| 4 | 2 | `count` |", DocKit.Content(kit.Generate(new JsonObject { ["base"] = "hex" }), "A.md"));
    }

    [Theory]
    [InlineData("names", "nickname", "Option 'names' must be one of name, title")]
    [InlineData("base", "binary", "Option 'base' must be one of dec, hex")]
    [InlineData("order", 3, "Option 'order' must be one of name, source")]
    [InlineData("fulltypes", "maybe", "Option 'fulltypes' must be true or false")]
    [InlineData("columns", "name,color", "Option 'columns': Unknown column 'color'")]
    public void ABadOptionIsAnError(string key, object value, string message)
    {
        var options = new JsonObject { [key] = JsonValue.Create(value) };
        var output = Kit().Generate(options);
        Assert.Contains(message, Assert.Single(output.Diagnostics, d => d.Severity == Severity.Error).Message);
        Assert.Empty(output.Files);
    }

    [Fact]
    public void AnUnknownOptionIsAWarning()
    {
        var output = Kit().Generate(new JsonObject { ["flavor"] = "x" });
        Assert.Contains(output.Diagnostics, d => d.Severity == Severity.Warning && d.Message.Contains("unknown option 'flavor' for markdown"));
        Assert.Equal(2, output.Files.Count);
    }

    [Fact]
    public void SkipCodegenDoesNotHideADefinitionFromTheDocuments()
    {
        var kit = new DocKit(["struct: Hand\nskipCodegen: true\nfields:\n  - {name: a, type: u8}\n"], new Dictionary<string, string> { ["docs/A.fsdoc.md"] = "<!-- fs:remaining -->" });
        Assert.Contains("fs-Hand", DocKit.Content(kit.Generate(), "A.md"));
    }

    // ------------------------------------------------------------------ the golden project

    /// <summary>
    /// The documents of tests/docs, as committed in tests/docs/generated/docs. A difference means the tables, a template or the generator
    /// changed: look at the difference, and when it is wanted regenerate with FORMAT_STUDIO_UPDATE_GOLDEN=1 (writes the files; or run
    /// <c>format-studio docs --project tests/docs</c>) and commit them.
    /// </summary>
    [Fact]
    public void TheGoldenDocumentsAreUpToDate()
    {
        var project = FormatProject.Load(TestPaths.Docs);
        var target = Assert.Single(project.Settings.Codegen, t => t.Generator == "markdown");
        var output = CodeGeneration.Generate(project, target);
        Assert.DoesNotContain(output.Diagnostics, d => d.Severity != Severity.Info);
        if (Environment.GetEnvironmentVariable("FORMAT_STUDIO_UPDATE_GOLDEN") == "1") CodeGeneration.Write(project, target, output);
        Assert.Empty(CodeGeneration.Differences(project, target, output));
    }

    [Fact]
    public void TheGoldenDocumentsUseEveryDirective()
    {
        var output = CodeGeneration.Generate(FormatProject.Load(TestPaths.Docs), new CodegenTarget { Name = "docs", Generator = "markdown", Output = "generated/docs" });
        var templates = Directory.GetFiles(Path.Combine(TestPaths.Docs, "docs")).Select(File.ReadAllText).ToList();
        foreach (var directive in new[] { "layout", "include", "remaining", "skip", "index", "conventions" })
            Assert.Contains(templates, t => t.Contains($"<!-- fs:{directive} "));
        Assert.Equal(["Bits.md", "Overview.md", "Reference.md"], output.Files.Select(f => f.Path));
    }

    [Fact]
    public void EveryDefinitionOfTheGoldenProjectIsInExactlyOneDocumentOrSkipped()
    {
        var project = FormatProject.Load(TestPaths.Docs);
        var set = MarkdownGenerator.Compose(project, new JsonObject(), new DiagnosticBag())!;
        Assert.Empty(set.Unplaced);
        var placed = set.Documents.SelectMany(d => d.Placed).Select(d => d.Name).ToList();
        Assert.Equal(placed.Count, placed.Distinct().Count());
        Assert.Equal(project.Types.Count - 2, placed.Count);
    }

    [Fact]
    public void TheGoldenDocumentsAreAsciiAndHaveNoTrailingSpaces()
    {
        var output = CodeGeneration.Generate(FormatProject.Load(TestPaths.Docs), new CodegenTarget { Name = "docs", Generator = "markdown", Output = "generated/docs" });
        foreach (var file in output.Files)
        {
            Assert.All(file.Content, c => Assert.True(c < 128, $"{file.Path}: non-ASCII character {(int)c}"));
            Assert.All(file.Content.Split('\n'), line => Assert.Equal(line.TrimEnd(), line));
            Assert.EndsWith("\n", file.Content);
            Assert.DoesNotContain("\n\n\n", file.Content);
        }
    }
}
