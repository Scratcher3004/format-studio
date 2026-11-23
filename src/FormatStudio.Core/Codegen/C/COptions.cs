using System.Text.Json.Nodes;

namespace FormatStudio.Codegen.C;

/// <summary>Options of the C generator.</summary>
public sealed class COptions
{
    /// <summary>Put in front of the names of the generated types, functions and files, e.g. <c>proto_</c>.</summary>
    public string Prefix { get; set; } = "";
    /// <summary>Name (after the prefix) of the packet id dispatch.</summary>
    public string Registry { get; set; } = "Packets";
    /// <summary>Types that are referenced but not generated (from the definitions' <c>skipCodegen</c>).</summary>
    public IReadOnlySet<string> Exclude { get; set; } = new HashSet<string>(StringComparer.Ordinal);
    /// <summary>Check min/max of numeric fields when reading.</summary>
    public bool ValidateRanges { get; set; }
    /// <summary>Reject enum values that are not members (unless the enum allows unknown values or is a flags enum) when reading.</summary>
    public bool ValidateEnums { get; set; }
    /// <summary>Reject invalid UTF-8 and, where <c>check</c> is strict, padding or fill that wouldn't re-encode the same.</summary>
    public bool ValidateStrings { get; set; } = true;
    /// <summary>Write the runtime (formatstudio.h, formatstudio.c) into the output.</summary>
    public bool IncludeRuntime { get; set; } = true;
    /// <summary>The folder of the runtime below the output folder, "" for the output folder itself.</summary>
    public string RuntimeFolder { get; set; } = "";

    public static IReadOnlyList<CodegenOption> Describe() =>
    [
        CodegenOption.Text("prefix", "Prefix", "", "Put in front of the names of generated types, functions and files, which C has no namespaces for. A library's definitions are named after the library (geo_Vec3)."),
        CodegenOption.Text("registry", "Registry name", "Packets", "The name (after the prefix) of the packet id dispatch."),
        CodegenOption.Bool("validateRanges", "Validate ranges", false, "Check min/max of numeric fields when reading."),
        CodegenOption.Bool("validateEnums", "Validate enums", false, "Reject values that are not enum members when reading (except flags enums and enums that allow unknown values)."),
        CodegenOption.Bool("validateStrings", "Validate strings", true, "Reject invalid UTF-8, and padding or fill that wouldn't re-encode the same where check is strict."),
        CodegenOption.Bool("includeRuntime", "Include runtime", true,
            "Write the runtime sources (formatstudio.h and formatstudio.c) into the output. Turn off when the runtime is a dependency."),
        CodegenOption.Text("runtimeFolder", "Runtime folder", "", "The folder of the runtime below the output folder, e.g. runtime; the generated code includes runtime/formatstudio.h.", true),
    ];

    public static COptions From(JsonObject options)
    {
        var read = new OptionReader(options, Describe());
        return new COptions
        {
            Prefix = read.Text("prefix"),
            Registry = read.Text("registry"),
            ValidateRanges = read.Bool("validateRanges"),
            ValidateEnums = read.Bool("validateEnums"),
            ValidateStrings = read.Bool("validateStrings"),
            IncludeRuntime = read.Bool("includeRuntime"),
            RuntimeFolder = read.Text("runtimeFolder").Trim('/'),
        };
    }
}
