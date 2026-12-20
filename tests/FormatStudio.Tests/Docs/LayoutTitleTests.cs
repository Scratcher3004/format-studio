using FormatStudio.Codegen.Docs;
using FormatStudio.Projects;
using static FormatStudio.Tests.Layout.LayoutKit;

namespace FormatStudio.Tests.Docs;

/// <summary>
/// A title is what a definition says about itself when it has no <c>doc</c> (docs/docs.md, docs/dsl.md), and it is the name only with
/// <c>names=title</c>. Also the sentence about the presence bytes of optionals that contain each other.
/// </summary>
public class LayoutTitleTests
{
    private static string Render(FormatProject project, string name, LayoutOptions? options = null) =>
        new LayoutMarkdown(project).Render(project.Find(name)!, options ?? new LayoutOptions { Block = LayoutBlock.Entry }, NoLinks.Instance);

    private static string[] Lines(string text) => text.Split('\n');

    [Fact]
    public void ATitleIsTheDescriptionOfADefinitionAndAFieldThatHaveNoDoc()
    {
        var project = Project("struct: T1\ntitle: Only a title\nfields:\n  - {name: a, type: u8, title: The first}\n");
        var lines = Lines(Render(project, "T1"));
        Assert.Equal("### T1<a id=\"fs-T1\"></a>", lines[0]);
        Assert.Equal("Only a title", lines[2]);
        Assert.Contains(lines, line => line.EndsWith("| `a` | `u8` | The first |", StringComparison.Ordinal));
    }

    [Fact]
    public void ADocWinsOverTheTitleAndTheTitleIsNotRepeated()
    {
        var project = Project("struct: T1\ntitle: The title\ndoc: The doc.\nfields:\n  - {name: a, type: u8, title: The first, doc: The first one.}\n");
        var text = Render(project, "T1");
        Assert.Contains("The doc.", text);
        Assert.Contains("The first one.", text);
        Assert.DoesNotContain("The title", text);
        Assert.DoesNotContain("The first |", text);
    }

    [Fact]
    public void AFieldTitleAndTheSentencesAfterItAreSeparatedByAFullStop()
    {
        var project = Project("struct: T1\nfields:\n  - {name: a, type: u8, title: The first, if: \"true\"}\n");
        Assert.Contains("| The first. Only present if `true`. |", Render(project, "T1", new LayoutOptions()));
    }

    [Fact]
    public void WithNamesTitleTheTitleIsTheNameAndNotTheDescription()
    {
        var project = Project("struct: T1\ntitle: Only a title\nfields:\n  - {name: a, type: u8, title: The first}\n");
        var text = Render(project, "T1", new LayoutOptions { Block = LayoutBlock.Entry, Names = NameStyle.Title });
        var lines = Lines(text);
        Assert.Equal("### Only a title<a id=\"fs-T1\"></a>", lines[0]);
        Assert.Equal(1, lines.Count(line => line.Contains("Only a title", StringComparison.Ordinal)));
        Assert.Equal(1, lines.Count(line => line.Contains("The first", StringComparison.Ordinal)));
        Assert.Contains(lines, line => line.EndsWith("| The first | `u8` |  |", StringComparison.Ordinal));
    }

    [Fact]
    public void MembersCasesAndBitFieldMembersSayTheirTitlesToo()
    {
        var project = Project(
            "enum: E\ntype: u8\nvalues:\n  a: {value: 0, title: Alpha}\n  b: {value: 1, title: Beta, doc: Second.}\n",
            "variant: V\ntag: u8\ncases:\n  - {name: x, tag: 0, type: u8, title: The x case}\n  - {name: y, tag: 1, title: The y case, doc: Why.}\n",
            "bitfield: B\ntype: u8\nfields:\n  - {name: lo, bits: 4, title: Low half}\n  - {name: hi, bits: 4, title: High half, doc: The upper nibble.}\n");
        var table = new LayoutOptions();
        Assert.Contains("| 0 | `a` | Alpha |", Render(project, "E", table));
        Assert.Contains("| 1 | `b` | Second. |", Render(project, "E", table));
        var variant = Render(project, "V", table);
        Assert.Contains("The x case |", variant);
        Assert.Contains("Why. |", variant);
        Assert.DoesNotContain("The y case", variant);
        var bits = Render(project, "B", table);
        Assert.Contains("Low half |", bits);
        Assert.Contains("The upper nibble. |", bits);
        Assert.DoesNotContain("High half", bits);
        // Shown as the names, the titles are not said again.
        var names = new LayoutOptions { Names = NameStyle.Title };
        Assert.DoesNotContain("| Alpha | Alpha |", Render(project, "E", names));
        Assert.Contains("| 0 | Alpha |  |", Render(project, "E", names));
    }

    [Fact]
    public void ATitleWithoutADocIsTheSummaryInAnIndex()
    {
        var kit = new DocKit(["struct: Titled\ntitle: A titled struct. More text.\nfields:\n  - {name: a, type: u8}\n"],
            new Dictionary<string, string> { ["docs/A.fsdoc.md"] = "<!-- fs:index -->\n\n<!-- fs:remaining -->\n" });
        var output = kit.Generate();
        Assert.Contains("- [`Titled`](#fs-Titled) - A titled struct.", DocKit.Content(output, "A.md"));
        var asNames = kit.Generate(new System.Text.Json.Nodes.JsonObject { ["names"] = "title" });
        Assert.Contains("- [A titled struct. More text.](#fs-Titled)", DocKit.Content(asNames, "A.md"));
    }

    [Fact]
    public void OptionalsInsideEachOtherHaveOneSentenceAboutTheirPresenceBytes()
    {
        var project = Project(
            "struct: One\nfields:\n  - {name: a, type: {optional: u8}}\n",
            "struct: Two\nfields:\n  - {name: a, type: {optional: {optional: u8}}}\n",
            "struct: Three\nfields:\n  - {name: a, type: {optional: {optional: {optional: u8}}}}\n",
            "struct: Wrapped\nfields:\n  - {name: a, type: {optional: {array: {optional: u8}, length: u8}}}\n");
        var table = new LayoutOptions();
        Assert.Contains("A presence byte (`bool`) comes first. |", Render(project, "One", table));
        var two = Render(project, "Two", table);
        Assert.Equal(1, CountOf(two, "presence byte"));
        Assert.Contains("A presence byte (`bool`) comes first for each of the 2 nested optional levels. |", two);
        Assert.Contains("for each of the 3 nested optional levels.", Render(project, "Three", table));
        // Optionals that are not directly inside each other say it once each.
        Assert.Equal(2, CountOf(Render(project, "Wrapped", table), "presence byte"));
    }

    private static int CountOf(string text, string part)
    {
        var count = 0;
        for (var i = text.IndexOf(part, StringComparison.Ordinal); i >= 0; i = text.IndexOf(part, i + part.Length, StringComparison.Ordinal)) count++;
        return count;
    }
}
