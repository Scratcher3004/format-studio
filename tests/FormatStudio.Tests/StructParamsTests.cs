using System.Text.Json.Nodes;
using FormatStudio.Dsl;
using FormatStudio.Model;
using FormatStudio.Projects;
using FormatStudio.Simulation;

namespace FormatStudio.Tests;

/// <summary>Structs with parameters: <c>params:</c>, arguments at the use site, validation and the simulator.</summary>
public class StructParamsTests
{
    private static FormatProject Project(params (string File, string Text)[] types)
    {
        var directory = TestPaths.NewTempDirectory();
        File.WriteAllText(Path.Combine(directory, "p.fstudio.yaml"), "name: p\ndefaults: {endian: big}\n");
        Directory.CreateDirectory(Path.Combine(directory, "types"));
        foreach (var (file, text) in types) File.WriteAllText(Path.Combine(directory, "types", file), text);
        return FormatProject.Load(directory);
    }

    internal static readonly (string, string)[] Types =
    [
        ("Mode.yaml", "enum: Mode\ntype: u8\nvalues:\n  off: 0\n  on: 1\n"),
        ("Section.yaml", """
            struct: Section
            params: {size: u8, wide: bool, mode: Mode}
            fields:
              - {name: items, type: "u8[size]"}
              - {name: extra, type: u16, if: wide}
              - {name: tail, type: u8, if: "mode == Mode::on"}
              - {name: doubled, type: u16, computed: "size * 2"}
            """),
        ("Container.yaml", """
            struct: Container
            fields:
              - size: u8
              - wide: bool
              - first: "Section(size, wide, Mode::on)"
              - second: "Section((size & 63) + 1, false, Mode::off)"
              - rest: "Section(2, true, Mode::off)[2]"
            """),
    ];

    [Fact]
    public void ArgumentsAreEvaluatedInTheUsingStruct()
    {
        var project = Project(Types);
        Assert.Empty(project.Diagnostics.Where(d => d.Severity == Severity.Error));
        var codec = new Codec(project);
        // size 1, wide; first: 1 item, extra, tail, doubled; second: 2 items, doubled; rest: 2 x (2 items, extra, doubled)
        var bytes = Convert.FromHexString("0101" + "AA" + "0010" + "05" + "0002" + "0102" + "0004" + "0304" + "0006" + "0004" + "0506" + "0007" + "0004");
        var result = codec.Decode("Container", bytes);
        Assert.True(result.Success, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        var value = (JsonObject)result.Value!;
        Assert.Equal(1L, (long)value["first"]!["items"]!.AsArray().Count);
        Assert.Equal(0x10L, (long)value["first"]!["extra"]!);
        Assert.Equal(5L, (long)value["first"]!["tail"]!);
        Assert.Null(value["second"]!["extra"]);
        Assert.Equal(2, value["second"]!["items"]!.AsArray().Count);
        Assert.Equal(2, value["rest"]!.AsArray().Count);

        var encoded = codec.Encode("Container", value);
        Assert.True(encoded.Success, string.Join("; ", encoded.Diagnostics.Select(d => d.Message)));
        Assert.Equal(bytes.Length, encoded.Bytes.Length);
    }

    [Fact]
    public void ARandomValueRoundTrips()
    {
        var project = Project(Types);
        var results = Simulator.Fuzz(project, [project.Find("Container")!], 7, 40).ToList();
        Assert.All(results, r => Assert.True(r.Success, string.Join("; ", r.Diagnostics.Select(d => d.Message))));
    }

    [Fact]
    public void ATopLevelTypeTakesConstantArguments()
    {
        var project = Project(Types);
        var result = new Codec(project).Decode("Section(1, false, Mode::off)", Convert.FromHexString("070002"));
        Assert.True(result.Success, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        Assert.Equal(7L, (long)result.Value!["items"]![0]!);
    }

    [Fact]
    public void TheDslRoundTrips()
    {
        var project = Project(Types);
        var section = (StructDef)project.Find("Section")!;
        Assert.Equal(["size", "wide", "mode"], section.Params.Select(p => p.Name));
        var container = (StructDef)project.Find("Container")!;
        var first = Assert.IsType<NamedRef>(container.Fields[2].Type);
        Assert.Equal(["size", "wide", "Mode::on"], first.Arguments);

        var text = DslWriter.Write(container);
        var reread = (StructDef)DslReader.Read(text, "Container.yaml", [])!;
        Assert.Equal(container.Fields.Select(f => f.Type.ToString()), reread.Fields.Select(f => f.Type.ToString()));
        Assert.Contains("params:", DslWriter.Write(section));
    }

    [Theory]
    [InlineData("Section(1, true)", "takes 3 argument")]
    [InlineData("Section", "takes 3 argument")]
    [InlineData("Section(size, wide, count)", "'count', which is not an earlier field")]
    public void WrongArgumentsAreReported(string reference, string message)
    {
        var project = Project([.. Types.Where(t => t.Item1 != "Container.yaml"),
            ("Bad.yaml", $"struct: Bad\nfields:\n  - size: u8\n  - wide: bool\n  - bad: \"{reference}\"\n  - count: u8\n")]);
        Assert.Contains(project.Diagnostics, d => d.Severity == Severity.Error && d.Message.Contains(message));
    }

    [Fact]
    public void ParametersAreOnlyForStructsUsedInStructFields()
    {
        var project = Project([.. Types.Where(t => t.Item1 != "Container.yaml"),
            ("Packet.yaml", "packet: Packet\nid: 1\nparams: {n: u8}\nfields:\n  - x: u8\n"),
            ("Alias.yaml", "alias: Alias\ntarget: \"Section(1, true, Mode::on)\"\n"),
            ("Plain.yaml", "struct: Plain\nfields:\n  - x: \"Mode(1)\"\n")]);
        var errors = project.Diagnostics.Where(d => d.Severity == Severity.Error).Select(d => d.Message).ToList();
        Assert.Contains(errors, m => m.Contains("Packet") || m.Contains("params"));
    }
}
