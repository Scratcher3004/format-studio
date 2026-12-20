using System.Text.Json.Nodes;
using FormatStudio.Model;
using FormatStudio.Projects;

namespace FormatStudio.Codegen.Docs;

/// <summary>
/// Generates the documentation of a project: the layout tables of its definitions, put together into markdown documents by the
/// templates in <c>docs/</c> (see <see cref="DocComposer"/>). The tables come from the definitions, the prose from the templates, which
/// no tool writes.
/// </summary>
public sealed class MarkdownGenerator : ICodeGenerator
{
    public const string GeneratorName = "markdown";

    public string Name => GeneratorName;

    public string Title => "Markdown (documentation)";

    public string Language => "markdown";

    public string Description =>
        "Markdown documents with the layout tables of the definitions (offset, size, type, notes of every field), composed with your own text from docs/**/*.fsdoc.md.";

    public string DefaultOutput => "generated/docs";

    public string Marker => DocComposer.Marker;

    public IReadOnlyList<CodegenOption> Options { get; } =
    [
        CodegenOption.List("sources", "Templates", $"Globs of the templates, relative to the project folder (default {DocOptions.DefaultSource}). Files whose name starts with _ are partials."),
        CodegenOption.Text("columns", "Columns", "", "The columns of struct tables, any of offset,size,name,type,notes in the order given. Empty: all, the offset only where it says something."),
        CodegenOption.Choice("names", "Names", ["name", "title"], "What names and headings show: the identifier, or the title when there is one."),
        CodegenOption.Choice("order", "Order", ["name", "source"], "The order of the definitions that remaining and index list: by name, or by the file they are in."),
        CodegenOption.Choice("offsets", "Offsets", ["auto", "always", "none", "relative"],
            "auto: the offset column only when it says something. always: also then. none: never. relative: 'after x' where the offset depends on the value."),
        CodegenOption.Choice("base", "Number base", ["dec", "hex"], "The base of offsets and sizes."),
        CodegenOption.Bool("fulltypes", "Full types", false, "Keep long arguments in types as they are instead of showing ... for them."),
        CodegenOption.Bool("complete", "Every definition", false, "A definition that no document has is an error instead of a warning."),
    ];

    /// <summary>The options of a target, with the defaults of <see cref="Options"/>. Problems with the values go to <paramref name="errors"/>.</summary>
    public static DocOptions ReadOptions(JsonObject options, IReadOnlyList<CodegenOption> descriptions, DiagnosticBag errors)
    {
        var read = new OptionReader(options, descriptions);
        var columns = DirectiveOptions.ParseColumns(read.Text("columns"), message => errors.Error($"Option 'columns': {message}"));
        return new DocOptions
        {
            Sources = read.List("sources").Order(StringComparer.Ordinal).ToList(),
            Order = read.Choice("order") == "source" ? DocOrder.Source : DocOrder.Name,
            Complete = read.Bool("complete"),
            Layout = new LayoutOptions
            {
                Columns = columns,
                Names = read.Choice("names") == "title" ? NameStyle.Title : NameStyle.Name,
                Offsets = read.Choice("offsets") switch
                {
                    "always" => OffsetMode.Always,
                    "none" => OffsetMode.None,
                    "relative" => OffsetMode.Relative,
                    _ => OffsetMode.Auto,
                },
                Base = read.Choice("base") == "hex" ? NumberBase.Hex : NumberBase.Decimal,
                FullTypes = read.Bool("fulltypes"),
            },
        };
    }

    /// <summary>The documents the options of a target make, without writing anything; null when an option is wrong (the errors are in <paramref name="errors"/>).</summary>
    public static DocSet? Compose(FormatProject project, JsonObject options, DiagnosticBag errors)
    {
        var docOptions = ReadOptions(options, new MarkdownGenerator().Options, errors);
        return errors.HasErrors ? null : new DocComposer(project, docOptions).Compose();
    }

    public GeneratedOutput Generate(FormatProject project, JsonObject options, IReadOnlySet<string> skipped)
    {
        var output = new GeneratedOutput();
        var docOptions = ReadOptions(options, Options, output.Diagnostics);
        if (output.Diagnostics.HasErrors)
        {
            // Which documents there are can't be told: the files that are there stay as they are.
            output.Incomplete = true;
            return output;
        }

        var composer = new DocComposer(project, docOptions);
        var set = composer.Compose();
        output.Diagnostics.AddRange(set.Diagnostics);
        output.Incomplete = set.Incomplete;
        foreach (var document in set.Documents)
        {
            if (document.Content != null) output.Files.Add(new GeneratedFile(document.Output, document.Content));
            else output.Retained.Add(document.Output);
        }

        // Every definition has a block of its own, for show --target markdown and the code tab of the web UI.
        foreach (var definition in project.Types.Values.Concat(project.Modules.Values.SelectMany(m => m.Types.Values)))
        {
            try
            {
                output.Fragments[definition.QualifiedName] = composer.Fragment(definition);
            }
            catch (FormatDefinitionException e)
            {
                output.Diagnostics.Warning($"{definition.QualifiedName}: {e.Message}");
            }
        }

        return output;
    }
}
