using System.Text.Json.Nodes;
using FormatStudio.Codegen;
using FormatStudio.Model;
using FormatStudio.Projects;

namespace FormatStudio.Tests.Docs;

/// <summary>Projects on disk for the document tests: definitions, templates and a <c>markdown</c> target in a new temporary folder.</summary>
internal sealed class DocKit
{
    public const string Header = "struct: Header\ndoc: The header. It starts the file.\nfields:\n  - {name: magic, type: i32, const: 0x4d434353, doc: Always the same.}\n  - {name: count, type: u16}\n  - {name: flags, type: u8}\n";
    public const string Entry = "struct: Entry\ndoc: One entry; it has a list.\nfields:\n  - {name: id, type: u32}\n  - {name: size, type: u8}\n  - {name: data, type: \"bytes[size]\"}\n";
    public const string Kind = "enum: Kind\ndoc: What an entry is.\ntype: u8\nvalues:\n  a: 0\n  b: 1\n";
    public const string Pair = "struct: Pair\nfields:\n  - {name: kind, type: Kind}\n  - {name: header, type: Header}\n";
    public const string Block = "alias: Block\ndoc: A block address.\ntype: u40\n";

    public string Directory { get; } = TestPaths.NewTempDirectory();

    /// <summary>The definitions go to <c>types/</c>, named after their first line.</summary>
    public DocKit(IEnumerable<string> definitions, IReadOnlyDictionary<string, string>? files = null, string settings = "")
    {
        File.WriteAllText(Path.Combine(Directory, "kit.fstudio.yaml"), "name: kit\ndescription: A kit for tests.\ndefaults:\n  endian: big\nsources: [types/**/*.yaml]\n" + settings);
        foreach (var definition in definitions)
        {
            var name = definition.Split('\n')[0].Split(':')[1].Trim();
            Write($"types/{name}.yaml", definition);
        }

        foreach (var (path, text) in files ?? new Dictionary<string, string>()) Write(path, text);
    }

    public string Write(string relative, string text)
    {
        var path = Path.Combine(Directory, relative);
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    public FormatProject Load() => FormatProject.Load(Directory);

    public static CodegenTarget Target(JsonObject? options = null, string output = "out") =>
        new() { Name = "docs", Generator = "markdown", Output = output, Options = options ?? [] };

    /// <summary>What the generator makes of the folder as it is now.</summary>
    public GeneratedOutput Generate(JsonObject? options = null) => CodeGeneration.Generate(Load(), Target(options));

    public string Text(string output, string relative) => File.ReadAllText(Path.Combine(Directory, output, relative));

    public static IEnumerable<string> Errors(GeneratedOutput output) =>
        output.Diagnostics.Where(d => d.Severity == Severity.Error).Select(d => d.ToString());

    public static string Content(GeneratedOutput output, string path) => output.Files.Single(f => f.Path == path).Content;
}
