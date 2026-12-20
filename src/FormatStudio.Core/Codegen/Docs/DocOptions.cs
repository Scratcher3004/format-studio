using System.Globalization;
using FormatStudio.Model;

namespace FormatStudio.Codegen.Docs;

/// <summary>The order of the definitions that <c>remaining</c> and <c>index</c> list.</summary>
public enum DocOrder
{
    /// <summary>By qualified name, ordinal.</summary>
    Name,
    /// <summary>By the file the definition is in (relative to the project folder), then by name.</summary>
    Source,
}

/// <summary>The options of a <c>markdown</c> target: what directives use when they say nothing.</summary>
public sealed record DocOptions
{
    /// <summary>Globs of templates, relative to the project folder; empty for <see cref="DefaultSource"/>.</summary>
    public IReadOnlyList<string> Sources { get; init; } = [];

    /// <summary>The defaults of layout blocks (columns, names, offsets, base, full types).</summary>
    public LayoutOptions Layout { get; init; } = new();

    public DocOrder Order { get; init; }

    /// <summary>Whether a definition that no document has is an error (otherwise a warning).</summary>
    public bool Complete { get; init; }

    public const string DefaultSource = "docs/**/*.fsdoc.md";
}

/// <summary>Reads the options of one directive, collecting what is wrong with them.</summary>
internal sealed class DirectiveOptions(Directive directive, DiagnosticBag errors)
{
    public static readonly string[] Display = ["as", "level", "doc", "columns", "names", "offsets", "base", "fulltypes", "alias", "cases", "hide"];
    public static readonly string[] Selection = ["kind", "match", "exclude", "order", "libraries"];
    public static readonly string[] Kinds = ["packet", "struct", "variant", "enum", "bitfield", "alias"];

    public bool Failed { get; private set; }

    public void Error(string message)
    {
        errors.Error(message, directive.Where);
        Failed = true;
    }

    /// <summary>Reports every option that is not in <paramref name="allowed"/>.</summary>
    public void Allow(params string[][] allowed)
    {
        var keys = allowed.SelectMany(a => a).ToList();
        foreach (var option in directive.Options.Where(o => !keys.Contains(o.Key)))
            Error($"Unknown option '{option.Key}' for fs:{directive.Name} ({string.Join(", ", keys)})");
    }

    /// <summary>The index of the value in <paramref name="names"/>, or null when the option is missing or wrong.</summary>
    public int? Choice(string key, params string[] names)
    {
        if (directive.Option(key) is not { } value) return null;
        var index = Array.FindIndex(names, n => string.Equals(n, value, StringComparison.OrdinalIgnoreCase));
        if (index >= 0) return index;
        Error($"The option '{key}' must be one of {string.Join(", ", names)}, not '{value}'");
        return null;
    }

    public bool? Bool(string key)
    {
        if (directive.Option(key) is not { } value) return null;
        if (bool.TryParse(value, out var flag)) return flag;
        Error($"The option '{key}' must be true or false, not '{value}'");
        return null;
    }

    public int? Int(string key, int min, int max)
    {
        if (directive.Option(key) is not { } value) return null;
        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= min && number <= max) return number;
        Error($"The option '{key}' must be a number from {min} to {max}, not '{value}'");
        return null;
    }

    /// <summary>A comma separated list; empty items are dropped. Null when the option is missing.</summary>
    public List<string>? List(string key) =>
        directive.Option(key)?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    public List<string>? KindList()
    {
        var kinds = List("kind");
        if (kinds == null) return null;
        foreach (var kind in kinds.Where(k => !Kinds.Contains(k))) Error($"Unknown kind '{kind}' ({string.Join(", ", Kinds)})");
        return kinds;
    }

    public List<LayoutColumn>? Columns() => ParseColumns(directive.Option("columns"), Error);

    /// <summary>The columns named in a comma separated list, or null when <paramref name="text"/> is null or empty.</summary>
    public static List<LayoutColumn>? ParseColumns(string? text, Action<string> error)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var columns = new List<LayoutColumn>();
        foreach (var name in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Enum.TryParse<LayoutColumn>(name, true, out var column) || !Enum.IsDefined(column) || name.All(char.IsDigit))
                error($"Unknown column '{name}' (offset, size, name, type, notes)");
            else if (columns.Contains(column))
                error($"The column '{name}' is named twice");
            else
                columns.Add(column);
        }

        return columns.Count == 0 ? null : columns;
    }

    /// <summary>
    /// The layout options of a directive on top of <paramref name="defaults"/>. <paramref name="block"/> is what the directive makes without
    /// <c>as</c>.
    /// </summary>
    public LayoutOptions Layout(LayoutOptions defaults, LayoutBlock block)
    {
        var level = Int("level", 1, 6) ?? defaults.Level;
        var result = defaults with
        {
            Block = Choice("as", "table", "entry") switch { 0 => LayoutBlock.Table, 1 => LayoutBlock.Entry, _ => block },
            Level = level,
            Doc = Bool("doc") ?? defaults.Doc,
            Columns = Columns() ?? defaults.Columns,
            Names = Choice("names", "name", "title") switch { 0 => NameStyle.Name, 1 => NameStyle.Title, _ => defaults.Names },
            Offsets = Choice("offsets", "auto", "always", "none", "relative") switch
            {
                0 => OffsetMode.Auto,
                1 => OffsetMode.Always,
                2 => OffsetMode.None,
                3 => OffsetMode.Relative,
                _ => defaults.Offsets,
            },
            Base = Choice("base", "dec", "hex") switch { 0 => NumberBase.Decimal, 1 => NumberBase.Hex, _ => defaults.Base },
            FullTypes = Bool("fulltypes") ?? defaults.FullTypes,
            Alias = Choice("alias", "auto", "rows", "paragraph") switch { 0 => AliasMode.Auto, 1 => AliasMode.Rows, 2 => AliasMode.Paragraph, _ => defaults.Alias },
            Cases = Choice("cases", "link", "expand") switch { 0 => CaseMode.Link, 1 => CaseMode.Expand, _ => defaults.Cases },
            Hide = List("hide") ?? defaults.Hide,
        };

        // The headings of an entry and of expanded cases sit at the level of the option, moved by the files that include the template.
        var highest = Math.Max(result.Block == LayoutBlock.Entry ? result.Level : 0, result.Cases == CaseMode.Expand ? result.Level + 1 : 0);
        if (highest + directive.Shift > 6) Error($"The heading would be level {highest + directive.Shift}; the highest is 6");
        return result with { Level = Math.Min(6, result.Level + directive.Shift) };
    }
}
