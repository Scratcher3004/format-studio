using FormatStudio.Codegen.Docs;
using FormatStudio.Model;
using FormatStudio.Projects;

namespace FormatStudio.Tests.Docs;

/// <summary>The lexer of templates: directives, quoting, fences, includes.</summary>
public class DocTemplateTests
{
    private static (List<DocNode> Nodes, DiagnosticBag Errors) Lex(string text)
    {
        var errors = new DiagnosticBag();
        return (DocTemplate.Lex(text, "docs/T.fsdoc.md", errors), errors);
    }

    private static Directive Only(string text)
    {
        var (nodes, errors) = Lex(text);
        Assert.Empty(errors);
        return Assert.IsType<Directive>(Assert.Single(nodes));
    }

    [Fact]
    public void ADirectiveHasANameArgumentsAndOptions()
    {
        var directive = Only("<!-- fs:layout Header Entry as=entry level=2 -->");
        Assert.Equal("layout", directive.Name);
        Assert.Equal(["Header", "Entry"], directive.Args);
        Assert.Equal([("as", "entry"), ("level", "2")], directive.Options.Select(o => (o.Key, o.Value)));
        Assert.Equal(new SourceLocation("docs/T.fsdoc.md", 1, 1), directive.Where);
    }

    [Theory]
    [InlineData("<!--fs:conventions-->")]
    [InlineData("   <!--   fs:conventions   -->   ")]
    [InlineData("<!-- fs:conventions -->\t")]
    public void SpacesAroundADirectiveDoNotMatter(string line) => Assert.Equal("conventions", Only(line).Name);

    [Fact]
    public void QuotedValuesKeepSpacesAndEscapes()
    {
        var directive = Only("<!-- fs:remaining match=\"types/a b/**\" exclude=\"say \\\"hi\\\"\" \"quoted positional\" back=\"a\\\\b\" -->");
        Assert.Equal("types/a b/**", directive.Option("match"));
        Assert.Equal("say \"hi\"", directive.Option("exclude"));
        Assert.Equal("a\\b", directive.Option("back"));
        Assert.Equal(["quoted positional"], directive.Args);
    }

    [Fact]
    public void AnEmptyValueIsKept() => Assert.Equal("", Only("<!-- fs:layout A hide= -->").Option("hide"));

    [Fact]
    public void AnArgumentWithAnEqualsSignThatIsNoKeyIsPositional() => Assert.Equal(["x.y=b", "1=2"], Only("<!-- fs:skip x.y=b 1=2 -->").Args);

    [Theory]
    [InlineData("<!-- fs:layout A as=\"entry -->", "A quoted value is not closed")]
    [InlineData("<!-- fs:layout A as=\"entry\"x -->", "A quoted value must be followed by a space")]
    [InlineData("<!-- fs:layout A as=entry as=table -->", "The option 'as' is given twice")]
    [InlineData("<!-- fs:layout A --> and more", "A directive must be one comment on a line of its own")]
    [InlineData("<!-- fs:layout A", "A directive must be one comment on a line of its own")]
    [InlineData("<!-- fs:Layout A -->", "The name of a directive is lower case: fs:layout, not fs:Layout")]
    public void BrokenDirectivesAreErrorsWithTheLine(string line, string message)
    {
        var (nodes, errors) = Lex("first\n" + line + "\nlast");
        var error = Assert.Single(errors);
        Assert.Equal(Severity.Error, error.Severity);
        Assert.Equal(new SourceLocation("docs/T.fsdoc.md", 2, 1), error.Source);
        Assert.Contains(message, error.Message);
        Assert.Equal(["first", "last"], nodes.OfType<ProseLine>().Select(p => p.Text));
    }

    [Fact]
    public void ProseAndOtherCommentsAreCopied()
    {
        var (nodes, errors) = Lex("# Title\n<!-- a comment -->\ntext <!-- fs:layout A --> text\n<!-- fs:layout A -->\n");
        Assert.Empty(errors);
        Assert.Equal(["# Title", "<!-- a comment -->", "text <!-- fs:layout A --> text"], nodes.OfType<ProseLine>().Select(p => p.Text));
        Assert.Single(nodes.OfType<Directive>());
        Assert.Equal(4, nodes.Count);
    }

    [Theory]
    [InlineData("    <!-- fs:layout A -->")]
    [InlineData("> <!-- fs:layout A -->")]
    [InlineData("- <!-- fs:layout A -->")]
    [InlineData("\t<!-- fs:layout A -->")]
    public void IndentedDirectivesAndThoseInListsAndQuotesAreText(string line)
    {
        var (nodes, errors) = Lex(line);
        Assert.Empty(errors);
        Assert.Equal(line, Assert.IsType<ProseLine>(Assert.Single(nodes)).Text);
    }

    [Theory]
    [InlineData("```")]
    [InlineData("~~~")]
    [InlineData("````md")]
    [InlineData("   ```text")]
    public void NothingInAFenceIsADirective(string fence)
    {
        var closer = new string(fence.Trim()[0], fence.Trim().TakeWhile(c => c == fence.Trim()[0]).Count());
        var (nodes, errors) = Lex($"{fence}\n<!-- fs:layout A -->\n<!-- fs:bad\n{closer}\n<!-- fs:conventions -->");
        Assert.Empty(errors);
        Assert.Equal([true, true, true, true, false], nodes.Select(n => n is ProseLine { InFence: true }));
        Assert.IsType<Directive>(nodes[^1]);
    }

    [Fact]
    public void AShorterFenceDoesNotCloseALongerOne()
    {
        var (nodes, _) = Lex("````\n```\n<!-- fs:conventions -->\n````\n<!-- fs:conventions -->");
        Assert.Equal(4, nodes.OfType<ProseLine>().Count());
        // Line 3 is still inside the fence, line 5 is behind it. (A short fence that closed the long one would make line 3 the directive.)
        Assert.Equal(5, Assert.Single(nodes.OfType<Directive>()).Where.Line);
        Assert.Equal([1, 2, 3, 4], nodes.OfType<ProseLine>().Select(p => p.Where.Line));
        Assert.All(nodes.OfType<ProseLine>(), p => Assert.True(p.InFence));
    }

    [Fact]
    public void AFenceOfTheOtherKindDoesNotCloseAFenceEither()
    {
        var (nodes, _) = Lex("```\n~~~\n<!-- fs:conventions -->\n```\n<!-- fs:conventions -->");
        Assert.Equal(5, Assert.Single(nodes.OfType<Directive>()).Where.Line);
    }

    [Fact]
    public void OnlyCrLfAndCrEndALineNotTheOtherUnicodeBreaks()
    {
        // U+0085, U+2028, U+2029 and the form feed are text, and the line numbers behind them stay right.
        var (nodes, errors) = Lex("a\u0085b " + "\x2028" + " c" + "\x2029" + "d\fe\r\n<!-- fs:Bad -->\rlast");
        Assert.Equal(new SourceLocation("docs/T.fsdoc.md", 2, 1), Assert.Single(errors).Source);
        Assert.Equal(["a\u0085b " + "\x2028" + " c" + "\x2029" + "d\fe", "last"], nodes.OfType<ProseLine>().Select(p => p.Text));
        Assert.Equal(3, nodes.OfType<ProseLine>().Last().Where.Line);
    }

    [Fact]
    public void ADirectiveNameInUpperCaseSaysSo()
    {
        var (nodes, errors) = Lex("<!--fs:Layout A-->");
        Assert.Empty(nodes);
        Assert.Equal("The name of a directive is lower case: fs:layout, not fs:Layout", Assert.Single(errors).Message);
    }

    [Fact]
    public void ACrLfAndABomAreNoProblem()
    {
        var (nodes, errors) = Lex("\uFEFF# A\r\n\r\n<!-- fs:conventions -->\r\ntext\r\n");
        Assert.Empty(errors);
        Assert.Equal(["# A", "", "text"], nodes.OfType<ProseLine>().Select(p => p.Text));
        Assert.Equal(3, Assert.IsType<Directive>(nodes[2]).Where.Line);
    }

    [Fact]
    public void AnEmptyTemplateHasNoNodes() => Assert.Empty(Lex("").Nodes);

    // ------------------------------------------------------------------ includes

    private static (List<DocNode> Nodes, DiagnosticBag Errors) Load(Dictionary<string, string> files, string root = "docs/Main.fsdoc.md")
    {
        var kit = new DocKit([DocKit.Header], files);
        var errors = new DiagnosticBag();
        return (DocTemplate.Load(new DocFiles(kit.Load()), root, errors), errors);
    }

    private static string Lines(IEnumerable<DocNode> nodes) => string.Join("|", nodes.OfType<ProseLine>().Select(p => p.Text));

    [Fact]
    public void AnIncludeIsExpandedWhereItIs()
    {
        var (nodes, errors) = Load(new()
        {
            ["docs/Main.fsdoc.md"] = "before\n<!-- fs:include _a.md -->\nafter\n",
            ["docs/_a.md"] = "inside\n<!-- fs:conventions -->\n",
        });
        Assert.Empty(errors);
        Assert.Equal("before|inside|after", Lines(nodes));
        Assert.Equal("docs/_a.md", nodes[1].Where.File);
        Assert.Equal("conventions", Assert.IsType<Directive>(nodes[2]).Name);
    }

    [Fact]
    public void IncludePathsAreRelativeToTheIncludingFile()
    {
        var (nodes, errors) = Load(new()
        {
            ["docs/Main.fsdoc.md"] = "<!-- fs:include parts/_a.md -->",
            ["docs/parts/_a.md"] = "a\n<!-- fs:include ../_b.md -->",
            ["docs/_b.md"] = "b",
        });
        Assert.Empty(errors);
        Assert.Equal("a|b", Lines(nodes));
    }

    [Fact]
    public void ShiftMovesHeadingsButNotFencedOnesAndAddsUpInNestedIncludes()
    {
        var (nodes, errors) = Load(new()
        {
            ["docs/Main.fsdoc.md"] = "# Top\n<!-- fs:include _a.md shift=1 -->",
            ["docs/_a.md"] = "# A\n```\n# not a heading\n```\n#hashtag\n<!-- fs:include _b.md shift=2 -->",
            ["docs/_b.md"] = "## B\n<!-- fs:layout X -->",
        });
        Assert.Empty(errors);
        Assert.Equal("# Top|## A|```|# not a heading|```|#hashtag|##### B", Lines(nodes));
        Assert.Equal(3, Assert.IsType<Directive>(nodes[^1]).Shift);
    }

    [Theory]
    [InlineData(1, "## Setext one||### Setext two")]
    [InlineData(2, "### Setext one||#### Setext two")]
    public void ShiftMovesHeadingsThatAreTextOverAnUnderlineToo(int shift, string expected)
    {
        var (nodes, errors) = Load(new()
        {
            ["docs/Main.fsdoc.md"] = $"<!-- fs:include _a.md shift={shift} -->",
            ["docs/_a.md"] = "Setext one\n==========\n\nSetext two\n---\n",
        });
        Assert.Empty(errors);
        Assert.Equal(expected, Lines(nodes));
        // The heading stays where its text is, for the messages about it.
        Assert.Equal(1, nodes[0].Where.Line);
        Assert.Equal(4, nodes[2].Where.Line);
    }

    [Fact]
    public void AParagraphRightUnderAnAtxHeadingCanBeASetextHeading()
    {
        var (nodes, errors) = Load(new()
        {
            ["docs/Main.fsdoc.md"] = "<!-- fs:include _a.md shift=1 -->",
            ["docs/_a.md"] = "# Title\nIntro text\n---\n",
        });
        Assert.Empty(errors);
        Assert.Equal("## Title|### Intro text", Lines(nodes));
    }

    [Fact]
    public void ATableIsNotMadeIntoAHeadingByTheLineAfterIt()
    {
        var (nodes, errors) = Load(new()
        {
            ["docs/Main.fsdoc.md"] = "<!-- fs:include _a.md shift=1 -->",
            ["docs/_a.md"] = "| a | b |\n|---|---|\n| 1 | 2 |\nafter table\n---\n",
        });
        Assert.Empty(errors);
        Assert.Equal("| a | b |||---|---||| 1 | 2 ||after table|---", Lines(nodes));
    }
    [Fact]
    public void AnUnderlinedHeadingOverSeveralLinesBecomesOneLine()
    {
        var (nodes, errors) = Load(new()
        {
            ["docs/Main.fsdoc.md"] = "<!-- fs:include _a.md shift=1 -->",
            ["docs/_a.md"] = "Long title that\n  goes on\n===\ntext\n",
        });
        Assert.Empty(errors);
        Assert.Equal("## Long title that goes on|text", Lines(nodes));
    }

    [Fact]
    public void WithoutAShiftAnUnderlinedHeadingIsCopiedAsItIs()
    {
        var (nodes, errors) = Load(new()
        {
            ["docs/Main.fsdoc.md"] = "<!-- fs:include _a.md -->\nSetext\n===\n",
            ["docs/_a.md"] = "Setext\n===\n",
        });
        Assert.Empty(errors);
        Assert.Equal("Setext|===|Setext|===", Lines(nodes));
    }

    [Fact]
    public void LinesThatLookLikeAnUnderlineButUnderNothingAreNotHeadings()
    {
        var (nodes, errors) = Load(new()
        {
            ["docs/Main.fsdoc.md"] = "<!-- fs:include _a.md shift=1 -->",
            // A rule after a blank line, after a list item and after a quote, an underline in a fence, indented code and a rule at the start.
            ["docs/_a.md"] = "---\ntext\n\n---\n- item\n---\n> quote\n---\n```\nin fence\n===\n```\n    code\n    ---\n",
        });
        Assert.Empty(errors);
        Assert.Equal("---|text||---|- item|---|> quote|---|```|in fence|===|```|    code|    ---", Lines(nodes));
    }

    [Fact]
    public void AnUnderlinedHeadingBeyondLevelSixIsAnErrorAtItsText()
    {
        var (_, errors) = Load(new()
        {
            ["docs/Main.fsdoc.md"] = "<!-- fs:include _a.md shift=5 -->",
            ["docs/_a.md"] = "ok\n\nToo deep\n---\n",
        });
        var error = Assert.Single(errors);
        Assert.Equal(new SourceLocation("docs/_a.md", 3, 1), error.Source);
        Assert.Contains("level 7", error.Message);
    }

    [Fact]
    public void AHeadingBeyondLevelSixIsAnError()
    {
        var (_, errors) = Load(new()
        {
            ["docs/Main.fsdoc.md"] = "<!-- fs:include _a.md shift=3 -->",
            ["docs/_a.md"] = "ok\n#### Too deep\n",
        });
        var error = Assert.Single(errors);
        Assert.Equal(new SourceLocation("docs/_a.md", 2, 1), error.Source);
        Assert.Contains("level 7", error.Message);
    }

    [Theory]
    [InlineData("<!-- fs:include -->", "takes one path")]
    [InlineData("<!-- fs:include a.md b.md -->", "takes one path")]
    [InlineData("<!-- fs:include _a.md extra=1 -->", "Unknown option 'extra'")]
    [InlineData("<!-- fs:include _a.md shift=7 -->", "'shift' must be a number from 0 to 6")]
    [InlineData("<!-- fs:include _a.md shift=x -->", "'shift' must be a number from 0 to 6")]
    [InlineData("<!-- fs:include _missing.md -->", "doesn't exist")]
    [InlineData("<!-- fs:include ../../outside.md -->", "outside the project folder")]
    [InlineData("<!-- fs:include ../../../../../../../../../../../../etc/passwd -->", "outside the project folder")]
    [InlineData("<!-- fs:include /etc/passwd -->", "must be relative")]
    [InlineData("<!-- fs:include C:/x.md -->", "must be relative")]
    [InlineData("<!-- fs:include ..\\x.md -->", "must be relative")]
    public void BadIncludesAreErrorsAtTheDirective(string line, string message)
    {
        var (_, errors) = Load(new() { ["docs/Main.fsdoc.md"] = "first\n" + line, ["docs/_a.md"] = "a" });
        var error = Assert.Single(errors);
        Assert.Contains(message, error.Message);
        Assert.Equal(new SourceLocation("docs/Main.fsdoc.md", 2, 1), error.Source);
    }

    [Fact]
    public void AnIncludeLoopIsAnErrorThatNamesTheLoop()
    {
        var (_, errors) = Load(new()
        {
            ["docs/Main.fsdoc.md"] = "<!-- fs:include _a.md -->",
            ["docs/_a.md"] = "<!-- fs:include _b.md -->",
            ["docs/_b.md"] = "text\n<!-- fs:include _a.md -->",
        });
        var error = Assert.Single(errors);
        Assert.Equal("Includes form a loop: docs/_a.md -> docs/_b.md -> docs/_a.md", error.Message);
        Assert.Equal(new SourceLocation("docs/_b.md", 2, 1), error.Source);
    }

    [Fact]
    public void ATemplateThatIncludesItselfIsALoop()
    {
        var (_, errors) = Load(new() { ["docs/Main.fsdoc.md"] = "<!-- fs:include Main.fsdoc.md -->" });
        Assert.Contains("loop", Assert.Single(errors).Message);
    }

    [Fact]
    public void IncludesThatAreTooDeepAreAnError()
    {
        var files = new Dictionary<string, string> { ["docs/Main.fsdoc.md"] = "<!-- fs:include _0.md -->" };
        for (var i = 0; i < DocTemplate.MaxIncludeDepth + 2; i++) files[$"docs/_{i}.md"] = $"<!-- fs:include _{i + 1}.md -->";
        files[$"docs/_{DocTemplate.MaxIncludeDepth + 2}.md"] = "end";
        var (_, errors) = Load(files);
        Assert.Contains("nested more than 16 deep", Assert.Single(errors).Message);
    }

    private static Dictionary<string, string> Chain(int includes)
    {
        // Main includes _1, _1 includes _2, ... the last one has text: `includes` includes are nested.
        var files = new Dictionary<string, string> { ["docs/Main.fsdoc.md"] = "<!-- fs:include _1.md -->" };
        for (var i = 1; i < includes; i++) files[$"docs/_{i}.md"] = $"<!-- fs:include _{i + 1}.md -->";
        files[$"docs/_{includes}.md"] = "end";
        return files;
    }

    [Fact]
    public void SixteenNestedIncludesAreFineAndSeventeenAreNot()
    {
        var (nodes, errors) = Load(Chain(DocTemplate.MaxIncludeDepth));
        Assert.Empty(errors);
        Assert.Equal("end", Lines(nodes));

        var (_, tooDeep) = Load(Chain(DocTemplate.MaxIncludeDepth + 1));
        var error = Assert.Single(tooDeep);
        Assert.Contains("nested more than 16 deep", error.Message);
        Assert.Equal(new SourceLocation($"docs/_{DocTemplate.MaxIncludeDepth}.md", 1, 1), error.Source);
    }

    [Fact]
    public void AnIncludeOutsideTheSandboxIsAnError()
    {
        var kit = new DocKit([DocKit.Header], new Dictionary<string, string> { ["docs/Main.fsdoc.md"] = "<!-- fs:include ../../x.md -->" });
        var project = kit.Load();
        var errors = new DiagnosticBag();
        DocTemplate.Load(new DocFiles(new FormatProject(project.Settings, project.Directory, project.FilePath) { Sandbox = FileSandbox.For(kit.Directory) }), "docs/Main.fsdoc.md", errors);
        Assert.Single(errors);
    }
}
