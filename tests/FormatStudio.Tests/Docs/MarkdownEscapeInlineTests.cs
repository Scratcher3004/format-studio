using FormatStudio.Codegen.Docs;

namespace FormatStudio.Tests.Docs;

/// <summary>The inline markdown of table cells and headings.</summary>
public class MarkdownEscapeInlineTests
{
    [Fact]
    public void ACodeSpanEndsAtARunOfTheSameLengthOnly()
    {
        // The span `a``<b>` has a run of two backticks inside; only the single one at the end closes it, so <b> is code.
        Assert.Equal("`a``<b>` and &lt;i&gt;", MarkdownEscape.Cell("`a``<b>` and <i>"));
        // A span of two backticks is not closed by a single one (or by three) inside.
        Assert.Equal("``a`<b>```<b>`` &lt;i&gt;", MarkdownEscape.Cell("``a`<b>```<b>`` <i>"));
    }

    [Fact]
    public void ARunWithoutAClosingRunOfItsLengthIsText()
    {
        Assert.Equal("\\`\\` a \\` b &lt;c&gt;", MarkdownEscape.Cell("`` a ` b <c>"));
    }

    [Fact]
    public void AStrayBacktickDoesNotPairWithACodeSpanThatFollowsIt()
    {
        // The sentence "Only present if `x > 1`." comes after the description in the same cell.
        Assert.Equal("Press \\` to open.", MarkdownEscape.Cell("Press ` to open."));
        Assert.Equal("a \\` b", MarkdownEscape.Heading("a ` b"));
    }

    [Fact]
    public void ATabInACodeSpanIsFourSpaces() => Assert.Equal("`a    b`", MarkdownEscape.CodeSpan("a\tb"));

    [Fact]
    public void PipesInsideAndOutsideOfCodeSpansAreEscapedInACell()
    {
        Assert.Equal("""`a \| b` \| c""", MarkdownEscape.Cell("`a | b` | c"));
        Assert.Equal("""`a \| b`""", MarkdownEscape.Cell("""`a \| b`"""));
    }

    [Fact]
    public void ABackslashInFrontOfACharacterEscapesIt()
    {
        Assert.Equal("""\*not emphasis\* and \`not code\`""", MarkdownEscape.Cell("""\*not emphasis\* and \`not code\`"""));
        Assert.Equal("a &lt;b&gt;", MarkdownEscape.Cell("""a \<b\>"""));
        // A backslash in front of a letter is just a backslash.
        Assert.Equal("""C:\temp""", MarkdownEscape.Cell("""C:\temp"""));
        // The backslash that is escaped does not escape what follows it.
        Assert.Equal("""\\`<b>`""", MarkdownEscape.Cell("""\\`<b>`"""));
    }

    [Fact]
    public void ABackslashAtTheEndOfALineIsABreakInACellAndStaysInAHeadingWithoutOne()
    {
        Assert.Equal("one<br>two", MarkdownEscape.Cell("one\\\ntwo"));
        // An escaped backslash is no break: the line ends in the text.
        Assert.Equal("one\\\\<br>two", MarkdownEscape.Cell("one\\\\\ntwo"));
        Assert.Equal("a b", MarkdownEscape.Heading("a\nb"));
    }

    [Fact]
    public void HeadingsKeepCodeSpansAndEscapeHtml() => Assert.Equal("`<T>` &lt;b&gt;", MarkdownEscape.Heading("`<T>` <b>"));
}
