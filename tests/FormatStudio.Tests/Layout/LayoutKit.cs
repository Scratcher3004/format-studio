using System.Text.Json.Nodes;
using FormatStudio.Dsl;
using FormatStudio.Layout;
using FormatStudio.Model;
using FormatStudio.Natives;
using FormatStudio.Projects;
using FormatStudio.Simulation;

namespace FormatStudio.Tests.Layout;

/// <summary>In-memory projects for the layout tests: definitions as DSL text, big endian by default.</summary>
internal static class LayoutKit
{
    public static FormatProject Project(params string[] definitions) => Project(Endian.Big, definitions);

    public static FormatProject Project(Endian endian, params string[] definitions) => Project(endian, null, definitions);

    public static FormatProject Project(Endian endian, NativeTypes? natives, params string[] definitions)
    {
        var settings = new ProjectSettings { Defaults = { Endian = endian } };
        var diagnostics = new DiagnosticBag();
        var types = definitions.Select((text, index) => DslReader.Read(text, $"types/Definition{index}.yaml", diagnostics)!).ToList();
        Assert.False(diagnostics.Any(d => d.Severity != Severity.Info), string.Join("\n", diagnostics));
        return FormatProject.InMemory(types, settings, natives);
    }

    /// <summary>A project with a struct <c>T</c> whose only field <c>f</c> has the given type (DSL text, flow style) and other definitions.</summary>
    public static FormatProject WithField(string type, params string[] others) =>
        Project([.. others, $"struct: T\nfields:\n  - {{name: f, type: {type}}}\n"]);

    /// <summary>The size of the type of a field, as text.</summary>
    public static string SizeOfField(string type, params string[] others)
    {
        var project = WithField(type, others);
        return new LayoutAnalyzer(project).Of((StructDef)project.Find("T")!).Rows[0].Size.Text();
    }

    /// <summary>A native type of at least three bytes, which nothing can read or write: only its size is used.</summary>
    public sealed class ThreeBytes : INativeType
    {
        public string Name => "threebytes";
        public string Description => "Three bytes";
        public IReadOnlyList<NativeParameter> Parameters { get; } = [];
        public int MinSize(NativeArguments args) => 3;
        public JsonNode? Read(INativeReader reader, NativeArguments args) => throw new NotSupportedException();
        public void Write(INativeWriter writer, NativeArguments args, JsonNode? value) => throw new NotSupportedException();
        public JsonNode? DefaultValue(NativeArguments args) => null;
        public JsonNode? RandomValue(NativeArguments args, Random random, int depth) => null;
        public NativeCodegen? Codegen(string generator) => null;
    }

    public static StructLayout LayoutOf(FormatProject project, string name) => new LayoutAnalyzer(project).Of((StructDef)project.Find(name)!);
}
