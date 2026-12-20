using System.Text.RegularExpressions;
using FormatStudio.Codegen;
using FormatStudio.Codegen.Docs;

namespace FormatStudio.Tests.Docs;

/// <summary>docs/docs.md says what the code does: the directives, options and examples in it are checked against the code.</summary>
public class DocsPageTests
{
    private static string Page { get; } = File.ReadAllText(Path.Combine(TestPaths.Root, "docs", "docs.md")).Replace("\r\n", "\n");

    private static readonly string[] Directives = ["layout", "include", "remaining", "skip", "index", "conventions"];

    /// <summary>The rows of the markdown table that follows the line <paramref name="heading"/>, first cell only.</summary>
    private static List<string> FirstCells(string heading)
    {
        var lines = Page.Split('\n');
        var start = Array.FindIndex(lines, l => l.StartsWith(heading, StringComparison.Ordinal));
        Assert.True(start >= 0, heading);
        return lines.Skip(start + 1).SkipWhile(l => !l.StartsWith('|')).TakeWhile(l => l.StartsWith('|')).Skip(2)
            .Select(l => l.Split('|')[1].Trim()).ToList();
    }

    private static IEnumerable<string> CodeKeys(string cell) => Regex.Matches(cell, "`([a-z]+)[=,`]").Select(m => m.Groups[1].Value);

    [Fact]
    public void TheDirectivesOfThePageAreTheOnesTheComposerKnows()
    {
        var named = Regex.Matches(Page, @"fs:([a-z]+)").Select(m => m.Groups[1].Value).Distinct().Order().ToList();
        Assert.Equal(Directives.Order(), named);

        var table = FirstCells("### Directives").Select(c => Regex.Match(c, "`fs:([a-z]+)").Groups[1].Value).ToList();
        Assert.Equal(Directives.Order(), table.Order());
    }

    [Fact]
    public void TheOptionsOfDirectivesAreTheOnesTheComposerReads()
    {
        var fromPage = new[] { "Options of `layout` and `remaining`:", "Options of `remaining` and `index` that pick definitions:" }
            .SelectMany(FirstCells).SelectMany(CodeKeys).ToHashSet();
        var known = DirectiveOptions.Display.Concat(DirectiveOptions.Selection).Append("group").ToHashSet();
        Assert.Equal(known.Order(), fromPage.Order());
    }

    [Fact]
    public void TheOptionsOfTheTargetAreTheOnesOfTheGenerator()
    {
        var fromPage = FirstCells("## Options of the target").Select(c => c.Trim('`'));
        Assert.Equal(new MarkdownGenerator().Options.Select(o => o.Key).Order(), fromPage.Order());
    }

    [Fact]
    public void TheDefaultsOfTheTargetOptionsAreTheOnesOfTheGenerator()
    {
        var generator = new MarkdownGenerator();
        var rows = Page.Split('\n').SkipWhile(l => !l.StartsWith("## Options of the target")).Where(l => l.StartsWith("| `")).Select(l => l.Split('|')).ToList();
        foreach (var option in generator.Options.Where(o => o.Kind is CodegenOptionKind.Choice or CodegenOptionKind.Bool))
        {
            var cell = rows.Single(r => r[1].Trim() == $"`{option.Key}`")[2].Trim().Trim('`');
            Assert.Equal(option.Default!.ToString().ToLowerInvariant(), cell);
        }
    }

    [Fact]
    public void TheExamplesOfTheTemplatesCompose()
    {
        // The quick start template and the inline reference example, on the fixture project.
        var blocks = Regex.Matches(Page, "```markdown\n(.*?)```", RegexOptions.Singleline).Select(m => m.Groups[1].Value).ToList();
        var quick = blocks.Single(b => b.Contains("fs:remaining"));
        var kit = new DocKit([], new Dictionary<string, string>());
        CopyFixtureTypes(kit.Directory);
        kit.Write("docs/Overview.fsdoc.md", quick);
        var output = kit.Generate();
        Assert.Empty(DocKit.Errors(output));
        var text = DocKit.Content(output, "Overview.md");
        Assert.Contains("A file starts with a header of 32 bytes.", text);
        Assert.Contains("<a id=\"fs-MainHeader\"></a>", text);
        Assert.Contains("## Everything else", text);
        Assert.Contains("## Structs", text);

        var inline = blocks.Single(b => b.Contains("[[value:"));
        kit.Write("docs/Overview.fsdoc.md", inline);
        output = kit.Generate();
        Assert.Empty(DocKit.Errors(output));
        Assert.Contains("The header is 32 bytes long and starts with 0x4d434353.", DocKit.Content(output, "Overview.md"));
    }

    [Fact]
    public void TheTableExampleIsWhatTheGeneratorMakes()
    {
        var example = Regex.Match(Page, "```markdown\n(<a id=\"fs-MainHeader\".*?)```", RegexOptions.Singleline).Groups[1].Value;
        Assert.NotEmpty(example);
        var kit = new DocKit([], new Dictionary<string, string>());
        CopyFixtureTypes(kit.Directory);
        kit.Write("docs/Overview.fsdoc.md", "<!-- fs:layout MainHeader BlockAddress FixedString7 -->\n");
        var text = DocKit.Content(kit.Generate(), "Overview.md");
        // The page shows some of the rows only; every row it shows is one of the generated ones.
        foreach (var line in example.Split('\n').Where(l => l.StartsWith("| ") && !l.StartsWith("| Offset")))
            Assert.Contains(line.Replace("| |", "|  |").TrimEnd(), text);
        Assert.Contains(example.Split('\n')[0], text);
    }

    [Fact]
    public void TheQuickStartTargetIsAValidTarget()
    {
        var block = Regex.Match(Page, "```yaml\ncodegen:\n  - name: docs\n(.*?)```", RegexOptions.Singleline).Groups[1].Value;
        Assert.Contains("generator: markdown", block);
        Assert.Contains("output: generated/docs", block);
    }

    [Fact]
    public void LinksToOtherPagesGoSomewhere()
    {
        foreach (var file in new[] { "docs.md", "codegen.md", "usage.md", "dsl.md", "generators.md", "testing.md", "../README.md" })
        {
            var path = Path.Combine(TestPaths.Root, "docs", file);
            foreach (Match link in Regex.Matches(File.ReadAllText(path), @"\]\(([a-z0-9./-]+\.md)(#[a-z0-9-]*)?\)"))
                Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(path)!, link.Groups[1].Value)), $"{file}: {link.Value}");
        }

        var readme = File.ReadAllText(Path.Combine(TestPaths.Root, "README.md"));
        Assert.Contains("(docs/docs.md)", readme);
        Assert.Contains("(docs.md)", File.ReadAllText(Path.Combine(TestPaths.Root, "docs", "codegen.md")));
    }

    [Fact]
    public void ThePageFollowsTheStyleOfTheDocumentation()
    {
        Assert.DoesNotContain('—', Page);
        Assert.DoesNotContain('–', Page);
        Assert.DoesNotContain("\t", Page);
        Assert.All(Page.Split('\n').Where(l => l.StartsWith("#")), h => Assert.DoesNotMatch(@"^#+ .*\b[A-Z][a-z]+ [A-Z][a-z]+\b", h));
    }

    private static void CopyFixtureTypes(string target)
    {
        File.Copy(Path.Combine(TestPaths.Docs, "docs.fstudio.yaml"), Path.Combine(target, "kit.fstudio.yaml"), true);
        foreach (var file in Directory.GetFiles(Path.Combine(TestPaths.Docs, "types"), "*.yaml", SearchOption.AllDirectories))
        {
            var destination = Path.Combine(target, Path.GetRelativePath(TestPaths.Docs, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, true);
        }
    }
}
