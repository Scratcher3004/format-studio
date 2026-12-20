using FormatStudio.Model;

namespace FormatStudio.Codegen.Docs;

/// <summary>How much of a definition's layout block there is: the table alone, or a heading and its description in front of it.</summary>
public enum LayoutBlock
{
    Table,
    Entry,
}

/// <summary>The columns of a struct table.</summary>
public enum LayoutColumn
{
    Offset,
    Size,
    Name,
    Type,
    Notes,
}

/// <summary>What the Name column and the headings show.</summary>
public enum NameStyle
{
    /// <summary>The identifier of the field or definition.</summary>
    Name,
    /// <summary>Its title, or the identifier when it has none.</summary>
    Title,
}

public enum OffsetMode
{
    /// <summary>The Offset column, unless fewer than two rows have an exact offset.</summary>
    Auto,
    /// <summary>The Offset column, always.</summary>
    Always,
    /// <summary>No Offset column.</summary>
    None,
    /// <summary>The Offset column, with "after x" where the offset is not exact.</summary>
    Relative,
}

public enum AliasMode
{
    /// <summary>Rows for aliases of strings and the like, a paragraph for other aliases.</summary>
    Auto,
    /// <summary>Rows where the alias can fall apart into rows.</summary>
    Rows,
    /// <summary>Always a paragraph.</summary>
    Paragraph,
}

public enum CaseMode
{
    /// <summary>The cases of a variant in one table, the types linked.</summary>
    Link,
    /// <summary>Also a table of the payload of every case with a struct.</summary>
    Expand,
}

/// <summary>What a layout block looks like. The defaults are those of the <c>markdown</c> generator.</summary>
public sealed record LayoutOptions
{
    public static IReadOnlyList<LayoutColumn> DefaultColumns { get; } = [LayoutColumn.Offset, LayoutColumn.Size, LayoutColumn.Name, LayoutColumn.Type, LayoutColumn.Notes];

    public LayoutBlock Block { get; init; } = LayoutBlock.Table;

    /// <summary>The heading level of an entry (1 to 6); the subheadings of expanded cases are one level below.</summary>
    public int Level { get; init; } = 3;

    /// <summary>Whether the description of the definition is in the block; null for what the block says: yes for an entry, no for a table.</summary>
    public bool? Doc { get; init; }

    /// <summary>The columns of a struct table; null for all of them, with the Offset column left out when it has nothing to say (see <see cref="OffsetMode.Auto"/>).</summary>
    public IReadOnlyList<LayoutColumn>? Columns { get; init; }

    public NameStyle Names { get; init; }

    public OffsetMode Offsets { get; init; }

    /// <summary>The base of offsets and sizes: <see cref="NumberBase.Decimal"/> or <see cref="NumberBase.Hex"/>.</summary>
    public NumberBase Base { get; init; } = NumberBase.Decimal;

    /// <summary>Whether long arguments in types stay as they are instead of being shortened.</summary>
    public bool FullTypes { get; init; }

    public AliasMode Alias { get; init; }

    public CaseMode Cases { get; init; }

    /// <summary>Fields that are left out of the table; their sizes still count for the offsets of the others.</summary>
    public IReadOnlyList<string> Hide { get; init; } = [];

    /// <summary>Whether the block has the anchor that links point to; a document has it once for each definition.</summary>
    public bool Anchor { get; init; } = true;

    public bool IncludesDoc => Doc ?? Block == LayoutBlock.Entry;
}
