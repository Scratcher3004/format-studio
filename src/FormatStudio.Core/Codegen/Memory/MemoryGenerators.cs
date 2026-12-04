using System.Text.Json.Nodes;
using FormatStudio.Codegen.Java;
using FormatStudio.Model;
using FormatStudio.Projects;

namespace FormatStudio.Codegen.Memory;

/// <summary>
/// Generates Java classes which read and write values in a <c>java.lang.foreign.MemorySegment</c> in place, at the fixed
/// offsets of their <see cref="MemoryLayouts">memory layout</see>.
/// </summary>
public sealed class JavaMemoryGenerator : ICodeGenerator
{
    public const string GeneratorName = "java-memory";

    public string Name => GeneratorName;

    public string Title => "Java (memory segments)";

    public string Language => "java";

    public string Description =>
        "Java 22+ classes that read and write fixed layouts in place in a java.lang.foreign.MemorySegment, e.g. mapped GPU buffers or files.";

    public string DefaultOutput => "generated/java";

    public string Marker => JavaGenerator.FileMarker;

    public IReadOnlyList<CodegenOption> Options { get; } =
    [
        CodegenOption.Text("package", "Package", "generated", "The package of the generated classes."),
        CodegenOption.Choice("unsigned", "Unsigned integers", ["widen", "signed"],
            "widen: the next larger type (u8/u16 → int, u32 → long), values that don't fit are rejected. signed: the signed type of the same size, keeping the bits."),
    ];

    public GeneratedOutput Generate(FormatProject project, JsonObject options, IReadOnlySet<string> skipped)
    {
        var read = new OptionReader(options, Options);
        return new JavaMemoryEmitter(project, skipped, read.Text("package"), read.Choice("unsigned") == "widen").Run();
    }
}

/// <summary>
/// Generates the GLSL declarations of <see cref="MemoryLayouts">memory layouts</see> which lie the same way in std430
/// buffers: one file with the enum constants and structs.
/// </summary>
public sealed class GlslGenerator : ICodeGenerator
{
    public const string GeneratorName = "glsl";

    public string Name => GeneratorName;

    public string Title => "GLSL (std430)";

    public string Language => "glsl";

    public string Description =>
        "GLSL structs, sizes and offsets of fixed layouts for std430 buffers and push constants. Definitions that std430 would lay out differently are errors.";

    public string DefaultOutput => "generated/glsl";

    public string Marker => JavaGenerator.FileMarker;

    public IReadOnlyList<CodegenOption> Options { get; } =
    [
        CodegenOption.Text("file", "File name", "layouts.glsl", "The file with all declarations, to put after #version."),
    ];

    public GeneratedOutput Generate(FormatProject project, JsonObject options, IReadOnlySet<string> skipped)
    {
        var file = new OptionReader(options, Options).Text("file");
        if (file.IndexOfAny(['/', '\\']) >= 0) throw new FormatDefinitionException("Option 'file' must be a file name without folders");
        return new GlslEmitter(project, skipped, file).Run();
    }
}
