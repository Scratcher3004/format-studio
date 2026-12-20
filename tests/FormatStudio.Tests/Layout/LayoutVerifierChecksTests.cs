using System.Text.Json.Nodes;
using FormatStudio.Layout;
using FormatStudio.Model;
using FormatStudio.Simulation;
using FormatStudio.Testing;
using static FormatStudio.Tests.Layout.LayoutKit;

namespace FormatStudio.Tests.Layout;

/// <summary>
/// What the checks of <see cref="LayoutVerifier"/> say when a layout and a decoded value disagree. A verifier that never fails proves nothing,
/// so each check is made to fail here with a value that a correct decoder could not give.
/// </summary>
public class LayoutVerifierChecksTests
{
    private static SpanNode Span(string name, int offset, int length) =>
        new() { Name = name, Path = name, Type = "u8", Offset = offset, Length = length };

    private static List<string> Failures(string definition, JsonObject value, int length, params SpanNode[] children)
    {
        var project = Project(definition);
        var structDef = (StructDef)project.Find("S")!;
        var layout = new LayoutAnalyzer(project).Of(structDef);
        var root = new SpanNode { Name = "$", Path = "$", Type = "S", Offset = 0, Length = length };
        root.Children.AddRange(children);
        var failures = new List<string>();
        LayoutVerifier.Compare(structDef, layout, new DecodeResult(value, root, new DiagnosticBag(), length), length, false, [], failures.Add, project);
        return failures;
    }

    private const string Conditional = "struct: S\nfields:\n  - {name: a, type: u8}\n  - {name: b, type: u8, if: \"a == 1\"}\n";

    [Fact]
    public void AValueThatMatchesTheLayoutHasNoFailures()
    {
        Assert.Empty(Failures(Conditional, new JsonObject { ["a"] = 1, ["b"] = 2 }, 2, Span("a", 0, 1), Span("b", 1, 1)));
        Assert.Empty(Failures(Conditional, new JsonObject { ["a"] = 0 }, 1, Span("a", 0, 1)));
    }

    [Fact]
    public void ARowThatIsAbsentFromTheValueMustHaveNoSpan()
    {
        var failures = Failures(Conditional, new JsonObject { ["a"] = 0 }, 2, Span("a", 0, 1), Span("b", 1, 1));
        Assert.Contains("S: b is absent in the value, but it has a span", failures);
    }

    [Fact]
    public void ARowThatIsNotConditionalMustHaveASpan()
    {
        var failures = Failures(Conditional, new JsonObject { ["a"] = 0 }, 0);
        Assert.Contains("S: a is not conditional, but it has no span", failures);
    }

    [Fact]
    public void ARowThatStartsElsewhereThanTheLayoutSaysFails()
    {
        var failures = Failures(Conditional, new JsonObject { ["a"] = 1, ["b"] = 2 }, 3, Span("a", 0, 1), Span("b", 2, 1));
        Assert.Contains("S: b starts at 2, the layout says 1", failures);
    }

    [Fact]
    public void ARowOfAnotherSizeThanTheLayoutSaysFails()
    {
        var failures = Failures(Conditional, new JsonObject { ["a"] = 1, ["b"] = 2 }, 3, Span("a", 0, 2), Span("b", 2, 1));
        Assert.Contains(failures, f => f.StartsWith("S: the size of a is 2"));
    }

    [Fact]
    public void ASizeOutsideTheIntervalOfTheTotalFails()
    {
        // The layout says 1 to 2 bytes; the value has 3.
        var failures = Failures(Conditional, new JsonObject { ["a"] = 1, ["b"] = 2 }, 3, Span("a", 0, 1), Span("b", 1, 1));
        Assert.Contains(failures, f => f.StartsWith("S: the total size is 3"));
    }

    private const string Counted = "struct: S\nfields:\n  - {name: count, type: u8}\n  - {name: data, type: \"u32[count]\"}\n";

    [Fact]
    public void ASizeThatIsAnExpressionMustBeWhatTheExpressionGivesForTheValue()
    {
        var value = new JsonObject { ["count"] = 2, ["data"] = new JsonArray(1, 2) };
        Assert.Empty(Failures(Counted, value, 9, Span("count", 0, 1), Span("data", 1, 8)));
        // 9 bytes are inside the interval of the row (0 or more), but two elements of 4 bytes are 8.
        var failures = Failures(Counted, value, 10, Span("count", 0, 1), Span("data", 1, 9));
        Assert.Equal(["S: the size of data is 9, but the expression count * 4 is 8"], failures);
    }

    [Fact]
    public void AnExpressionThatCantBeEvaluatedIsAFailure()
    {
        // The value has no `count`, as if the layout named a field that the decoder never reads.
        var failures = Failures(Counted, new JsonObject { ["data"] = new JsonArray() }, 1, Span("count", 0, 1), Span("data", 1, 0));
        Assert.Contains(failures, f => f.StartsWith("S: the size of data is the expression count * 4, which can't be evaluated"));
    }

    [Fact]
    public void ASizeThatIsAnExpressionWorksOutParametersAndEnums()
    {
        const string definition = "struct: S\nparams: {n: u8}\nfields:\n  - {name: data, type: \"u16[n + 1]\"}\n";
        var project = Project(definition);
        var structDef = (StructDef)project.Find("S")!;
        var layout = new LayoutAnalyzer(project).Of(structDef);
        var root = new SpanNode { Name = "$", Path = "$", Type = "S", Offset = 0, Length = 6 };
        root.Children.Add(Span("data", 0, 6));
        var failures = new List<string>();
        var decoded = new DecodeResult(new JsonObject { ["data"] = new JsonArray(1, 2, 3) }, root, new DiagnosticBag(), 6);
        LayoutVerifier.Compare(structDef, layout, decoded, 6, false, ["2"], failures.Add, project);
        Assert.Empty(failures);
        LayoutVerifier.Compare(structDef, layout, decoded, 6, false, ["3"], failures.Add, project);
        Assert.Equal(["S(3): the size of data is 6, but the expression (n + 1) * 2 is 8"], failures);
    }

    [Fact]
    public void ARowThatFollowsAnotherMustStartWhereThatEnds()
    {
        var failures = Failures("struct: S\nfields:\n  - {name: n, type: varint32}\n  - {name: a, type: u8}\n", new JsonObject { ["n"] = 1, ["a"] = 2 }, 3,
            Span("n", 0, 1), Span("a", 2, 1));
        Assert.Contains("S: a starts at 2, but after n + 0 it would be 1", failures);
    }

    [Fact]
    public void ARowThatFollowsAnotherThatHasNoSpanFails()
    {
        var failures = Failures("struct: S\nfields:\n  - {name: n, type: varint32}\n  - {name: a, type: u8}\n", new JsonObject { ["n"] = 1, ["a"] = 2 }, 2, Span("a", 1, 1));
        Assert.Contains("S: a is said to follow n, which has no span", failures);
    }

    [Fact]
    public void PaddingThatLeavesAnUnevenLengthFails()
    {
        var failures = Failures("struct: S\nfields:\n  - {name: n, type: varint32}\n  - {name: pad, type: {align: 4}}\n", new JsonObject { ["n"] = 1 }, 5,
            Span("n", 0, 1), Span("pad", 1, 4));
        Assert.Contains("S: after pad the data isn't a multiple of 4 bytes from its start", failures);
    }
}
