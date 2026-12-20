using FormatStudio.Codegen.Memory;
using FormatStudio.Dsl;
using FormatStudio.Layout;
using FormatStudio.Model;
using FormatStudio.Projects;
using FormatStudio.Simulation;
using static FormatStudio.Tests.Layout.LayoutKit;

namespace FormatStudio.Tests.Layout;

/// <summary>The layout analyzer against the other places that know sizes: <c>FixedWireSize</c> and the memory layouts.</summary>
public class LayoutCrossCheckTests
{
    public static TheoryData<string> Directories => [TestPaths.JavaSample, TestPaths.BitStreams, TestPaths.Docs];

    [Theory]
    [MemberData(nameof(Directories))]
    public void AFixedWireSizeIsTheExactTotal(string directory)
    {
        var project = FormatProject.Load(directory);
        var analyzer = new LayoutAnalyzer(project);
        var compared = 0;
        foreach (var definition in project.Types.Values.OrderBy(d => d.Name, StringComparer.Ordinal))
        {
            if (project.FixedWireSize(new NamedRef(definition.Name)) is not { } fixedSize) continue;
            var size = analyzer.SizeOf(definition);
            Assert.True(size.IsExact, $"{definition.Name} has the fixed size {fixedSize}, but the layout says {size}");
            Assert.Equal(fixedSize, size.Min);
            compared++;
        }

        Assert.True(compared > 0 || directory == TestPaths.BitStreams, $"No definition of {directory} has a fixed size");
    }

    [Fact]
    public void TheFixtureHasFixedSizesToCompare()
    {
        var project = FormatProject.Load(TestPaths.Docs);
        var analyzer = new LayoutAnalyzer(project);
        Assert.Equal(8, project.FixedWireSize(new NamedRef("ChunkLocation")));
        Assert.Equal(16, project.FixedWireSize(new NamedRef("MainTableEntry")));
        Assert.Equal(36, project.FixedWireSize(new NamedRef("JournalRecord")));
        Assert.Equal(8, project.FixedWireSize(new NamedRef("FixedString7")));
        Assert.Equal(SizeRange.Exact(8), analyzer.SizeOf(project.Find("FixedString7")!));
        Assert.Equal(SizeRange.Exact(36), analyzer.SizeOf(project.Find("JournalRecord")!));
        // The section header is exactly one block through its exact align, although FixedWireSize doesn't know that.
        Assert.Null(project.FixedWireSize(new NamedRef("SectionHeader")));
        Assert.Equal(SizeRange.Exact(512), analyzer.SizeOf(project.Find("SectionHeader")!));
        Assert.Equal(SizeRange.Exact(32), analyzer.SizeOf(project.Find("MainHeader")!));
    }

    [Fact]
    public void VirtualFieldsAreNotPartOfTheFixedWireSize()
    {
        var project = Project("struct: S\nfields:\n  - {name: a, type: u8}\n  - {name: b, type: u32, computed: \"a * 2\", virtual: true}\n  - {name: c, type: u8}\n");
        Assert.Equal(2, project.FixedWireSize(new NamedRef("S")));
        var encoded = new Codec(project).Encode("S", System.Text.Json.Nodes.JsonNode.Parse("{\"a\": 1, \"c\": 2}"));
        Assert.True(encoded.Success, string.Join("\n", encoded.Diagnostics));
        Assert.Equal(2, encoded.Bytes.Length);
        Assert.Equal(SizeRange.Exact(2), new LayoutAnalyzer(project).SizeOf(project.Find("S")!));
    }

    [Fact]
    public void AConditionalVirtualFieldStillMakesTheSizeVariable()
    {
        var project = Project("struct: S\nfields:\n  - {name: a, type: u8}\n  - {name: b, type: u32, computed: \"a * 2\", virtual: true, if: \"a > 1\"}\n");
        Assert.Null(project.FixedWireSize(new NamedRef("S")));
    }

    [Fact]
    public void MemoryLayoutsHaveTheSameOffsetsAndSizes()
    {
        var project = Project(Endian.Little,
            "enum: Mode\ntype: u8\nvalues: {add: 0, subtract: 1}\n",
            "struct: Point\nfields:\n  - {name: x, type: i32}\n  - {name: y, type: f32}\n",
            "struct: Tagged\nfields:\n  - {name: tag, type: u16, const: 0xbeef}\n  - {name: mode, type: Mode}\n  - {name: point, type: Point}\n",
            "struct: Compound\nfields:\n  - {name: mode, type: Mode}\n  - {name: raw, type: \"bytes[5]\"}\n  - {name: grid, type: \"f32[3][2]\"}\n  - {name: halves, type: \"f16[3]\"}\n" +
            "  - {name: points, type: \"Point[3]\"}\n  - {name: tagged, type: Tagged}\n  - {name: all, type: \"Tagged[2]\"}\n  - {name: last, type: u64be}\n");
        var memory = new MemoryLayouts(project);
        var analyzer = new LayoutAnalyzer(project);
        foreach (var name in new[] { "Point", "Tagged", "Compound" })
        {
            var structDef = (StructDef)project.Find(name)!;
            var expected = memory.Of(structDef);
            var layout = analyzer.Of(structDef);
            Assert.Equal(expected.Fields.Select(f => f.Offset), layout.Rows.Select(r => r.Offset!.Value));
            Assert.Equal(expected.Fields.Select(f => f.Type.Size), layout.Rows.Select(r => r.Size.Min));
            Assert.Equal(SizeRange.Exact(expected.Size), layout.Total);
        }
    }

    [Fact]
    public void TheFixtureIsAValidProject()
    {
        var project = FormatProject.Load(TestPaths.Docs);
        Assert.DoesNotContain(project.Diagnostics, d => d.Severity != Severity.Info);
    }
}
