using System.Diagnostics;
using FormatStudio.Layout;
using FormatStudio.Model;
using static FormatStudio.Tests.Layout.LayoutKit;

namespace FormatStudio.Tests.Layout;

/// <summary>Definitions that contain each other: the sizes of the group are found together, in the same way whatever is asked first, and without walking every way through it.</summary>
public class LayoutAnalyzerCycleTests
{
    private static string[] CompleteGraph(int count) => Enumerable.Range(0, count).Select(i =>
        $"struct: T{i}\nfields:\n" + string.Concat(Enumerable.Range(0, count).Select(j => $"  - {{name: f{j}, type: \"T{j}?\"}}\n"))).ToArray();

    private static string[] Ring(int count) => Enumerable.Range(0, count).Select(i =>
        $"struct: S{i}\nfields:\n" + string.Concat(Enumerable.Range(1, 3).Select(k => $"  - {{name: f{k}, type: \"S{(i + k) % count}[]\"}}\n"))).ToArray();

    private static string[] SizesOf(string[] definitions, string prefix, IEnumerable<int> order)
    {
        var project = Project(definitions);
        var analyzer = new LayoutAnalyzer(project);
        foreach (var i in order) _ = analyzer.SizeOf(project.Find($"{prefix}{i}")!);
        return Enumerable.Range(0, definitions.Length).Select(i => analyzer.SizeOf(project.Find($"{prefix}{i}")!).Text()).ToArray();
    }

    [Fact]
    public void StructsThatAllHoldEachOtherAreMeasuredInNoTime()
    {
        // Every definition holds every definition as an optional: 20 structs have 20! ways through the group.
        var watch = Stopwatch.StartNew();
        var sizes = SizesOf(CompleteGraph(20), "T", Enumerable.Range(0, 20));
        watch.Stop();
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"Took {watch.Elapsed}");
        // Twenty presence bytes at the least, and nothing bounds the nesting.
        Assert.All(sizes, size => Assert.Equal("20+", size));
    }

    [Fact]
    public void ARingOfListsIsMeasuredInNoTime()
    {
        var watch = Stopwatch.StartNew();
        var sizes = SizesOf(Ring(30), "S", Enumerable.Range(0, 30));
        watch.Stop();
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"Took {watch.Elapsed}");
        // Three length prefixes of one byte (the default) and any number of items.
        Assert.All(sizes, size => Assert.Equal("3+", size));
    }

    [Fact]
    public void AGroupHasTheSameSizesWhateverIsAskedFirst()
    {
        var definitions = CompleteGraph(6);
        var expected = SizesOf(definitions, "T", [0, 1, 2, 3, 4, 5]);
        Assert.Equal(expected, SizesOf(definitions, "T", [5, 4, 3, 2, 1, 0]));
        Assert.Equal(expected, SizesOf(definitions, "T", [3, 0]));
        Assert.Equal(expected, SizesOf(definitions, "T", [4]));
    }

    [Fact]
    public void TheRowsOfAStructInAGroupAreTheSameInEveryOrder()
    {
        // Besides the totals, the rows (their sizes and offsets) don't depend on where the work started.
        string[] definitions =
        [
            "struct: A\nfields:\n  - {name: x, type: u8}\n  - {name: b, type: \"B?\"}\n  - {name: y, type: u16}\n",
            "struct: B\nfields:\n  - {name: a, type: \"A?\"}\n  - {name: z, type: u32}\n",
        ];
        string Rows(params string[] order)
        {
            var project = Project(definitions);
            var analyzer = new LayoutAnalyzer(project);
            foreach (var name in order) _ = analyzer.Of((StructDef)project.Find(name)!);
            return string.Join(";", new[] { "A", "B" }.SelectMany(n => analyzer.Of((StructDef)project.Find(n)!).Rows.Select(r => $"{n}.{r.Name}:{r.Offset}:{r.After}:{r.Size}")));
        }

        Assert.Equal(Rows("A", "B"), Rows("B", "A"));
        Assert.Equal(Rows("A"), Rows("B"));
    }

    [Fact]
    public void ATypeThatHoldsItselfWithoutAWayOutHasNoSizeAndCountsAsZeroOrMore()
    {
        // No value of X can be written: its size is unknown, and what holds it counts it as 0+.
        var project = Project("struct: X\nfields:\n  - {name: x, type: X}\n", "struct: Y\nfields:\n  - {name: a, type: X}\n  - {name: b, type: u8}\n");
        var analyzer = new LayoutAnalyzer(project);
        Assert.Equal("0+", analyzer.SizeOf(project.Find("X")!).Text());
        Assert.Equal("1+", analyzer.SizeOf(project.Find("Y")!).Text());
    }

    [Fact]
    public void ATypeThatHoldsItselfOnlyInAListHasItsMinimum()
    {
        var project = Project("struct: Dir\nfields:\n  - {name: name, type: u16}\n  - {name: children, type: \"Dir[]\"}\n");
        var layout = LayoutOf(project, "Dir");
        Assert.Equal("3+", layout.Total.Text());
        Assert.Equal(["2", "1+"], layout.Rows.Select(r => r.Size.Text()));
    }

    [Fact]
    public void AMinimumIsTheSmallestValueThatCanBeWritten()
    {
        // A tree is a leaf (2 bytes with the tag) or a node of two trees, so no tree is smaller than 2 bytes, and the nodes are 4.
        // A cut at 0+ where the type comes round again would say 1+ and 2+.
        var project = Project(
            "variant: Tree\ntag: u8\ncases:\n  - {name: leaf, tag: 0, type: u8}\n  - {name: node, tag: 1, type: Node}\n",
            "struct: Node\nfields:\n  - {name: l, type: Tree}\n  - {name: r, type: Tree}\n");
        var analyzer = new LayoutAnalyzer(project);
        Assert.Equal("2+", analyzer.SizeOf(project.Find("Tree")!).Text());
        Assert.Equal("4+", analyzer.SizeOf(project.Find("Node")!).Text());
    }

}
