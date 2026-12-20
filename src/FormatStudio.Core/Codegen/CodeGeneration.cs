using System.Text;
using System.Text.Json.Nodes;
using FormatStudio.Model;
using FormatStudio.Projects;

namespace FormatStudio.Codegen;

/// <param name="TypeName">The definition the file was generated from, or null for shared files (registry, runtime).</param>
public sealed record GeneratedFile(string Path, string Content, string? TypeName = null);

public sealed class GeneratedOutput
{
    public List<GeneratedFile> Files { get; } = [];
    public DiagnosticBag Diagnostics { get; } = [];

    /// <summary>The code of definitions which don't have files of their own (all in one file), by qualified name.</summary>
    public Dictionary<string, string> Fragments { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Paths (as in <see cref="GeneratedFile.Path"/>) of files the generator couldn't produce this time, e.g. a document with
    /// an error. They are current as far as <see cref="CodeGeneration.Write"/>, <see cref="CodeGeneration.Differences"/> and the
    /// removal of stale files go: whatever is there stays untouched, so a good file isn't replaced by a broken one or deleted.
    /// </summary>
    public HashSet<string> Retained { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Set when the generator couldn't tell which files the target has, e.g. for a wrong option or templates it couldn't find. Files it
    /// made are still written, but <see cref="CodeGeneration.Write"/> and <see cref="CodeGeneration.Differences"/> leave the other generated
    /// files alone instead of taking them for stale, so that an error doesn't delete good output.
    /// </summary>
    public bool Incomplete { get; set; }

    /// <summary>The (first) file generated from a definition, or null (aliases are inlined, definitions with skipCodegen are skipped).</summary>
    public GeneratedFile? FileOf(string typeName) => Files.FirstOrDefault(f => f.TypeName == typeName);

    /// <summary>All files generated from a definition: one for most languages, a header and a source file for C.</summary>
    public IReadOnlyList<GeneratedFile> FilesOf(string typeName) => Files.Where(f => f.TypeName == typeName).ToList();

    /// <summary>
    /// The code generated from a definition as one text, to show it: that of its file, or the files one after the other,
    /// each led by a comment with its path.
    /// </summary>
    public string? CodeOf(string typeName) => FilesOf(typeName) switch
    {
        [] => Fragments.GetValueOrDefault(typeName),
        [var file] => file.Content,
        var files => string.Join("\n", files.Select(f => $"// {f.Path}\n{f.Content}")),
    };
}

/// <summary>A language (and I/O model) code can be generated for.</summary>
public interface ICodeGenerator
{
    /// <summary>The <c>generator</c> of codegen targets, e.g. <c>csharp</c>.</summary>
    string Name { get; }
    /// <summary>Shown in the UI, e.g. "C# (spans)".</summary>
    string Title { get; }
    /// <summary>The language of the output, e.g. for syntax highlighting: <c>csharp</c>, <c>java</c>.</summary>
    string Language { get; }
    string Description { get; }
    /// <summary>The output folder of new targets, relative to the project.</summary>
    string DefaultOutput { get; }
    /// <summary>The first line of every generated file; only files starting with it are overwritten or deleted.</summary>
    string Marker { get; }
    IReadOnlyList<CodegenOption> Options { get; }

    /// <param name="skipped">Definitions that are not generated but referenced (see <see cref="TypeDef.SkipCodegen"/>).</param>
    GeneratedOutput Generate(FormatProject project, JsonObject options, IReadOnlySet<string> skipped);
}

public sealed class WriteSummary
{
    public string OutputDirectory { get; init; } = "";
    public List<string> Written { get; } = [];
    public List<string> Deleted { get; } = [];
    public List<string> Refused { get; } = [];
    public int Unchanged { get; set; }
}

/// <summary>
/// Runs code generators and writes their output. Generated files only go to the target's output folder inside the
/// project; existing files are only replaced or deleted when they carry the generator's marker. Copying the output into
/// a source tree is a manual, reviewed step.
/// </summary>
public static class CodeGeneration
{
    /// <summary>A target with the generator's defaults, e.g. to preview code of a project without targets.</summary>
    public static CodegenTarget DefaultTarget(ICodeGenerator generator) =>
        new() { Name = generator.Name, Generator = generator.Name, Output = generator.DefaultOutput };

    /// <summary>
    /// The project's codegen target with this name, else its first one with this generator, else a target with the
    /// generator's defaults; null when there is neither.
    /// </summary>
    public static CodegenTarget? FindTarget(FormatProject project, string name)
    {
        var targets = project.Settings.Codegen;
        return targets.FirstOrDefault(t => t.Name == name) ?? targets.FirstOrDefault(t => t.Generator == name)
            ?? (project.Generators.Find(name) is { } generator ? DefaultTarget(generator) : null);
    }

    public static GeneratedOutput Generate(FormatProject project, CodegenTarget target)
    {
        var generator = project.Generators.Get(target.Generator);
        GeneratedOutput output;
        try
        {
            output = generator.Generate(project, target.Options, Excluded(project, target));
        }
        catch (FormatDefinitionException e)
        {
            // An invalid option value.
            output = new GeneratedOutput();
            output.Incomplete = true;
            output.Diagnostics.Error($"Target '{target.Name}': {e.Message}");
        }

        // A generator without its plugin knows no options; that it can't generate is reported already.
        if (generator is DeclaredGenerator { Implementation: null }) return output;
        foreach (var key in target.Options.Select(o => o.Key).Where(key => generator.Options.All(o => o.Key != key)))
            output.Diagnostics.Warning(key == "exclude"
                ? $"Target '{target.Name}': the option 'exclude' was replaced by 'skipCodegen' in the definitions; it is ignored"
                : $"Target '{target.Name}': unknown option '{key}' for {generator.Name}");
        return output;
    }

    /// <summary>The definitions a target doesn't generate: those whose <c>skipCodegen</c> names it, its generator, or all targets.</summary>
    public static IReadOnlySet<string> Skipped(FormatProject project, CodegenTarget target) =>
        project.Types.Values.Where(d => d.SkipCodegen?.Skips(target.Name, target.Generator) == true).Select(d => d.Name).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// The definitions a target references but doesn't generate, by qualified name: the <see cref="Skipped"/> ones and
    /// those of libraries whose dependency says <c>codegen: {skip: true}</c>.
    /// </summary>
    public static IReadOnlySet<string> Excluded(FormatProject project, CodegenTarget target)
    {
        var excluded = Skipped(project, target).ToHashSet(StringComparer.Ordinal);
        foreach (var dependency in project.Settings.Dependencies.Where(d => d.SkipCodegen))
        {
            if (project.Modules.TryGetValue(dependency.Library, out var module))
                excluded.UnionWith(module.Types.Values.Select(d => d.QualifiedName));
        }

        return excluded;
    }

    /// <summary>Checks a target before it is saved: the project has its generator and the output folder stays inside the project.</summary>
    public static void Check(FormatProject project, CodegenTarget target)
    {
        project.Generators.Get(target.Generator);
        if (string.IsNullOrWhiteSpace(target.Name)) throw new FormatDefinitionException("A codegen target needs a name");
        CheckOutput(target.Output);
    }

    /// <summary>Checks an output folder: relative, inside the project folder and not the project folder itself.</summary>
    public static void CheckOutput(string output)
    {
        if (string.IsNullOrWhiteSpace(output)) throw new FormatDefinitionException("A codegen target needs an output folder");
        if (Path.IsPathRooted(output)) throw new FormatDefinitionException("The output folder must be relative to the project folder");
        var parts = output.Split('/', '\\');
        var depth = 0;
        foreach (var part in parts)
        {
            depth += part switch { ".." => -1, "." or "" => 0, _ => 1 };
            if (depth < 0) throw new FormatDefinitionException($"The output folder {output} is outside the project folder");
        }

        if (depth == 0) throw new FormatDefinitionException("The output folder can't be the project folder itself");
    }

    /// <summary>The full path of a target's output folder, which has to be inside the project folder.</summary>
    private static string OutputDirectory(FormatProject project, CodegenTarget target)
    {
        var directory = project.Sandbox.Check(Path.GetFullPath(target.Output, project.Directory));
        var projectDirectory = Path.GetFullPath(project.Directory) + Path.DirectorySeparatorChar;
        if (!(directory + Path.DirectorySeparatorChar).StartsWith(projectDirectory, StringComparison.Ordinal))
            throw new FormatDefinitionException($"The output folder {directory} is outside the project folder {project.Directory}");
        return directory;
    }

    /// <summary>
    /// The full path of a generated file in the output folder. A path that is rooted or leaves the folder (<c>..</c>) is a
    /// bug of the generator, and refused rather than written: generators only write inside the output folder.
    /// </summary>
    private static string CheckedPath(string directory, string relative)
    {
        // A colon is a drive prefix (C:/x), which only Windows takes as rooted, or a stream name: not a path in the folder on any system.
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || relative.StartsWith('/') || relative.StartsWith('\\')
            || relative.Contains(':') || relative.Split('/', '\\').Contains(".."))
            throw new FormatDefinitionException($"The generated path '{relative}' isn't a path inside the output folder");
        var path = Path.GetFullPath(Path.Combine(directory, relative));
        if (!path.StartsWith(Path.TrimEndingDirectorySeparator(directory) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new FormatDefinitionException($"The generated path '{relative}' is outside the output folder {directory}");
        return path;
    }

    /// <summary>The full paths of the files and the retained paths of an output, all checked: the first bad one throws before anything is done.</summary>
    private static (List<string> Files, List<string> Retained) Paths(FormatProject project, string directory, GeneratedOutput output) =>
    (
        output.Files.Select(file => project.Sandbox.Check(CheckedPath(directory, file.Path))).ToList(),
        output.Retained.Order(StringComparer.Ordinal).Select(path => project.Sandbox.Check(CheckedPath(directory, path))).ToList()
    );

    /// <summary>The generated files of a folder which are not among the current ones.</summary>
    private static List<string> Stale(FormatProject project, string directory, string marker, IReadOnlySet<string> current)
    {
        var stale = new List<string>();
        if (!Directory.Exists(directory)) return stale;
        foreach (var path in project.Sandbox.EnumerateFiles(directory, recursive: true))
        {
            if (current.Contains(Path.GetFullPath(path))) continue;
            using var reader = new StreamReader(path);
            var buffer = new char[marker.Length];
            if (reader.ReadBlock(buffer) == buffer.Length && new string(buffer) == marker) stale.Add(path);
        }

        return stale;
    }

    /// <summary>
    /// How a target's output folder differs from <paramref name="output"/>, one line per file that
    /// <see cref="Write"/> would write or delete; empty when it is up to date. Line endings don't count, so that a
    /// checkout which converts them is up to date. Nothing is written.
    /// </summary>
    public static IReadOnlyList<string> Differences(FormatProject project, CodegenTarget target, GeneratedOutput output)
    {
        var marker = project.Generators.Get(target.Generator).Marker;
        var directory = OutputDirectory(project, target);
        var paths = Paths(project, directory, output);
        var current = new HashSet<string>(paths.Retained.Concat(paths.Files), StringComparer.Ordinal);
        var differences = new List<string>();
        for (var i = 0; i < output.Files.Count; i++)
        {
            var file = output.Files[i];
            var path = paths.Files[i];
            if (!File.Exists(path)) differences.Add($"missing: {path}");
            else if (File.ReadAllText(path).ReplaceLineEndings("\n") != file.Content.ReplaceLineEndings("\n")) differences.Add($"differs: {path}");
        }

        if (!output.Incomplete) differences.AddRange(Stale(project, directory, marker, current).Select(path => $"no longer generated: {path}"));
        return differences;
    }

    public static WriteSummary Write(FormatProject project, CodegenTarget target, GeneratedOutput output, bool clean = true)
    {
        var generator = project.Generators.Get(target.Generator);
        var marker = generator.Marker;
        var directory = OutputDirectory(project, target);

        // Every path is checked before the first file is written, so that a bad one leaves the folder as it was.
        var paths = Paths(project, directory, output);
        var summary = new WriteSummary { OutputDirectory = directory };
        var written = new HashSet<string>(paths.Retained.Concat(paths.Files), StringComparer.Ordinal);
        for (var i = 0; i < output.Files.Count; i++)
        {
            var file = output.Files[i];
            var path = paths.Files[i];
            if (File.Exists(path))
            {
                var existing = File.ReadAllText(path);
                if (existing == file.Content)
                {
                    summary.Unchanged++;
                    continue;
                }

                if (!existing.StartsWith(marker, StringComparison.Ordinal))
                {
                    summary.Refused.Add(path);
                    continue;
                }
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, file.Content, new UTF8Encoding(false));
            summary.Written.Add(path);
        }

        if (clean && !output.Incomplete)
        {
            foreach (var path in Stale(project, directory, marker, written))
            {
                File.Delete(path);
                summary.Deleted.Add(path);
            }
        }

        return summary;
    }
}
