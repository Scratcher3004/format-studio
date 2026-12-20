using System.Globalization;
using System.Text;
using FormatStudio.Layout;
using FormatStudio.Model;
using FormatStudio.Projects;
using FormatStudio.Simulation;

namespace FormatStudio.Codegen.Docs;

/// <summary>
/// The layout table of a definition as markdown: for a struct or packet its fields in wire order with offset, size, type and notes; for
/// an enum, bit field, variant and alias the table or paragraph that fits. The text is a pure function of the definitions and the options,
/// without anything that differs between machines or runs.
/// </summary>
/// <remarks>
/// Every block is the facts of the definition in a paragraph (with the anchor that links point to), then the table. An entry has
/// a heading and the description of the definition in front of it. Tables are plain pipe tables without padding, so that a change of one
/// cell is a change of one line.
/// </remarks>
public sealed class LayoutMarkdown(FormatProject project, LayoutAnalyzer? analyzer = null)
{
    private readonly LayoutAnalyzer _analyzer = analyzer ?? new LayoutAnalyzer(project);

    /// <summary>One row of a table: the layout row, and the notes to show instead of those of the field.</summary>
    private sealed record TableRow(LayoutRow Row, string? Notes = null);

    public FormatProject Project => project;

    public LayoutAnalyzer Analyzer => _analyzer;

    /// <summary>The block of a definition: no final line break, paragraphs separated by an empty line.</summary>
    public string Render(TypeDef definition, LayoutOptions options, ILinkResolver links)
    {
        var blocks = new List<string>();
        var entry = options.Block == LayoutBlock.Entry;
        var anchor = options.Anchor ? DocAnchors.Element(definition) : "";
        if (entry)
        {
            blocks.Add(new string('#', Math.Clamp(options.Level, 1, 6)) + " " + MarkdownEscape.Heading(Title(definition, options)) + anchor);
            anchor = "";
        }

        if (options.IncludesDoc && MarkdownEscape.Block(Describe(definition.Doc, definition.Title, options)) is { Length: > 0 } doc) blocks.Add(doc);
        blocks.AddRange(definition switch
        {
            StructDef structDef => StructBlocks(structDef, options, links, anchor),
            EnumDef enumDef => EnumBlocks(enumDef, options, links, anchor),
            BitfieldDef bitfield => BitfieldBlocks(bitfield, options, links, anchor),
            VariantDef variant => VariantBlocks(variant, options, links, anchor),
            AliasDef alias => AliasBlocks(alias, options, links, anchor),
            _ => [anchor],
        });
        return string.Join("\n\n", blocks.Where(b => b.Length > 0));
    }

    private static string Title(TypeDef definition, LayoutOptions options) =>
        options.Names == NameStyle.Title && !string.IsNullOrWhiteSpace(definition.Title) ? definition.Title : definition.Name;

    /// <summary>
    /// What a definition, member or case says about itself: its <c>doc</c>, or its <c>title</c> when it has no <c>doc</c> (unless the
    /// title is already shown as the name, with <c>names=title</c>).
    /// </summary>
    private static string? Describe(string? doc, string? title, LayoutOptions options) =>
        !string.IsNullOrWhiteSpace(doc) ? doc : options.Names == NameStyle.Title || string.IsNullOrWhiteSpace(title) ? null : title;

    private static string Code(string text, bool cell = false) => MarkdownEscape.CodeSpan(text, cell);

    // ------------------------------------------------------------------ structs

    private IEnumerable<string> StructBlocks(StructDef definition, LayoutOptions options, ILinkResolver links, string anchor)
    {
        var layout = _analyzer.Of(definition);
        var rows = layout.Rows.Where(r => !options.Hide.Contains(r.Name)).Select(r => new TableRow(r)).ToList();
        var sentences = new List<string>();
        if (definition.IsPacket) sentences.Add(PacketSentence(definition));
        if (layout.Unit == LayoutUnit.Bits) sentences.Add("Made of bits, most significant bit first.");
        sentences.Add($"Size: {DocText.SizeText(layout.Total, layout.Unit, options.Base)}.");
        if (layout.Unit == LayoutUnit.Bytes && definition.Fields.Any(f => !f.Virtual && DocText.HasMultiByteNumber(f.Type, project)))
            sentences.Add(DocText.ByteOrder(project.Defaults.Endian));
        if (ColumnsOf(rows, options).Contains(LayoutColumn.Offset))
            sentences.Add(DocText.OffsetsFrom(definition.IsPacket ? "the packet data" : "the structure", layout.Unit));
        yield return anchor + string.Join(" ", sentences);

        // The description of a protocol belongs to its packets, as a paragraph of its own.
        if (definition.IsPacket)
            foreach (var protocol in project.ProtocolsOf(definition))
                if (MarkdownEscape.Block(protocol.Doc) is { Length: > 0 } protocolDoc)
                    yield return $"Protocol {Code(protocol.Name)}: {protocolDoc}";

        if (definition.Params.Count > 0)
        {
            var parameters = definition.Params.Select(p => $"{Code(p.Name)} ({Code(DocTypeText.Plain(p.Type, project, options.FullTypes))})");
            yield return $"Parameters: {string.Join(", ", parameters)}.";
        }

        if (definition.Weight != null) yield return $"Weight in a list with a total: {Code(definition.Weight)}.";

        yield return rows.Count == 0 ? "It has no fields." : RowTable(rows, layout.Unit, definition, options, links);
    }

    private string PacketSentence(StructDef packet)
    {
        var id = packet.TextId != null ? DocText.Quoted(packet.TextId) : packet.Id is { } number ? LayoutNumbers.Format(number, packet.IdBase) : null;
        if (id == null) return "Packet without an id.";
        var details = new List<string>();
        if (packet.Groups.Count > 0) details.Add($"{(packet.Groups.Count == 1 ? "group" : "groups")} {string.Join(", ", packet.Groups.Select(g => Code(g)))}");
        var protocols = project.ProtocolsOf(packet).Select(p => Code(p.Name)).ToList();
        if (protocols.Count > 0) details.Add($"{(protocols.Count == 1 ? "protocol" : "protocols")} {string.Join(", ", protocols)}");
        return $"Packet id {Code(id)}" + (details.Count > 0 ? $" ({string.Join("; ", details)})" : "") + ".";
    }

    /// <summary>The columns of a table of rows: those asked for, and the offsets only where they say something (two rows have an exact one).</summary>
    private static List<LayoutColumn> ColumnsOf(IReadOnlyList<TableRow> rows, LayoutOptions options)
    {
        var columns = (options.Columns is { Count: > 0 } ? options.Columns : LayoutOptions.DefaultColumns).ToList();
        if (options.Offsets == OffsetMode.None)
            columns.Remove(LayoutColumn.Offset);
        else if (options.Columns is not { Count: > 0 } && options.Offsets == OffsetMode.Auto && rows.Count(r => r.Row.Offset != null) < 2)
            columns.Remove(LayoutColumn.Offset);
        if (columns.Count == 0) columns.Add(LayoutColumn.Name);
        return columns;
    }

    /// <summary>A table of rows with the sentence that says what its offsets count from, when it has an offset column.</summary>
    private string WithOffsets(IReadOnlyList<TableRow> rows, string start, LayoutUnit unit, StructDef? owner, LayoutOptions options, ILinkResolver links)
    {
        var table = RowTable(rows, unit, owner, options, links);
        return ColumnsOf(rows, options).Contains(LayoutColumn.Offset) ? DocText.OffsetsFrom(start, unit) + "\n\n" + table : table;
    }

    /// <summary>Whether the tags of a variant are text. A variant with a tag that can't be worked out (an alias that contains itself) counts as numbers.</summary>
    private bool IsStringTag(VariantDef variant)
    {
        try
        {
            return project.TagKind(variant) == VariantTagKind.String;
        }
        catch (FormatDefinitionException)
        {
            return false;
        }
    }

    /// <summary>A table of layout rows, with the columns the options ask for.</summary>
    private string RowTable(IReadOnlyList<TableRow> rows, LayoutUnit unit, StructDef? owner, LayoutOptions options, ILinkResolver links)
    {
        var columns = ColumnsOf(rows, options);

        var table = new List<string[]>
        {
            columns.Select(c => c switch
            {
                LayoutColumn.Offset => unit == LayoutUnit.Bits ? "Bit" : "Offset",
                LayoutColumn.Size => unit == LayoutUnit.Bits ? "Bits" : "Size",
                LayoutColumn.Name => "Name",
                LayoutColumn.Type => "Type",
                _ => "Notes",
            }).ToArray(),
        };
        foreach (var row in rows) table.Add(columns.Select(c => RowCell(row, c, owner, options, links)).ToArray());
        return Table(table, columns.Select(c => c is LayoutColumn.Offset or LayoutColumn.Size).ToArray());
    }

    private string RowCell(TableRow tableRow, LayoutColumn column, StructDef? owner, LayoutOptions options, ILinkResolver links)
    {
        var row = tableRow.Row;
        switch (column)
        {
            case LayoutColumn.Offset:
                if (row.Offset is { } offset) return LayoutNumbers.Format(offset, options.Base);
                if (options.Offsets == OffsetMode.Relative && row.After != null && !options.Hide.Contains(row.After))
                    return $"after {Code(row.After, true)}" + (row.AfterDistance > 0 ? $" + {LayoutNumbers.Format(row.AfterDistance, options.Base)}" : "");
                return "-";
            case LayoutColumn.Size:
                return row.Size.Expression != null ? Code(row.Size.Expression, true) : row.Size.PlainText(options.Base);
            case LayoutColumn.Name:
                return NameCell(row, options);
            case LayoutColumn.Type:
                return TypeCellOf(row, options, links);
            default:
                if (tableRow.Notes != null) return tableRow.Notes;
                if (row.Field != null && owner != null) return DocText.FieldNotes(row.Field, owner, project, options.Names != NameStyle.Title);
                return row.Kind == RowKind.Synthetic ? DocText.SyntheticNotes(row, project) : "";
        }
    }

    private static string NameCell(LayoutRow row, LayoutOptions options)
    {
        if (row.Kind == RowKind.Synthetic) return MarkdownEscape.Cell(row.Name);
        if (options.Names == NameStyle.Title && !string.IsNullOrWhiteSpace(row.Field?.Title)) return MarkdownEscape.Cell(row.Field!.Title);
        return Code(row.Name, true);
    }

    private string TypeCellOf(LayoutRow row, LayoutOptions options, ILinkResolver links)
    {
        switch (row.Role)
        {
            case SyntheticRole.Length:
                return TypeCell(PrefixOf(row.Type!), options, links);
            case SyntheticRole.Characters when row.Type is StringRef str:
                return TypeCell(str with { Length = LengthSpec.Default, Padding = StringPadding.None, Check = null, Max = null }, options, links);
            case SyntheticRole.Content or SyntheticRole.Fill:
                return Code("bytes", true);
            default:
                return row.Type == null ? "" : TypeCell(row.Type, options, links);
        }
    }

    private PrimitiveRef PrefixOf(TypeRef type) => type switch
    {
        StringRef str => str.Length.Prefix ?? project.Defaults.Length,
        BytesRef bytes => bytes.Length.Prefix ?? project.Defaults.Length,
        _ => project.Defaults.Length,
    };

    /// <summary>A type as inline markdown: code, with the names of documented definitions linked.</summary>
    private string TypeCell(TypeRef type, LayoutOptions options, ILinkResolver links, bool cell = true)
    {
        var result = new StringBuilder();
        var code = new StringBuilder();

        void Flush()
        {
            if (code.Length == 0) return;
            result.Append(Code(code.ToString(), cell));
            code.Clear();
        }

        foreach (var segment in DocTypeText.Of(type, project, options.FullTypes))
        {
            if (segment.Definition != null && links.LinkTo(segment.Definition) is { } target)
            {
                Flush();
                result.Append('[').Append(Code(segment.Text, cell)).Append("](").Append(target).Append(')');
            }
            else
            {
                code.Append(segment.Text);
            }
        }

        Flush();
        return result.ToString();
    }

    /// <summary>A pipe table without padding; <paramref name="right"/> says which columns are right aligned.</summary>
    private static string Table(IReadOnlyList<string[]> rows, IReadOnlyList<bool> right)
    {
        var lines = new List<string>
        {
            Line(rows[0]),
            "|" + string.Concat(right.Select(r => r ? "---:|" : "---|")),
        };
        lines.AddRange(rows.Skip(1).Select(Line));
        return string.Join("\n", lines);

        static string Line(string[] cells) => "| " + string.Join(" | ", cells) + " |";
    }

    // ------------------------------------------------------------------ enums

    private IEnumerable<string> EnumBlocks(EnumDef definition, LayoutOptions options, ILinkResolver links, string anchor)
    {
        var sentences = new List<string>
        {
            $"Enum on {Code(DocTypeText.Plain(definition.Type, project))} ({DocText.WireText(definition.Type, project, options.Base)}).",
        };
        // A flags enum is open in every generator and in the simulator, so it never says that other values are not allowed.
        if (definition.Flags) sentences.Add("Flags: values are combined with bitwise or.");
        if (definition.AllowUnknown) sentences.Add("Values that are not listed are kept.");
        else if (!definition.Flags) sentences.Add("Other values are not allowed.");
        yield return anchor + string.Join(" ", sentences);

        if (definition.Members.Count == 0)
        {
            yield return "It has no values.";
            yield break;
        }

        var rows = new List<string[]> { new[] { "Value", "Name", "Notes" } };
        foreach (var member in definition.Members)
        {
            var name = options.Names == NameStyle.Title && !string.IsNullOrWhiteSpace(member.Title) ? MarkdownEscape.Cell(member.Title) : Code(member.Name, true);
            rows.Add([LayoutNumbers.Format(member.Value, member.Base), name, MarkdownEscape.Cell(Describe(member.Doc, member.Title, options))]);
        }

        yield return Table(rows, [true, false, false]);
    }

    // ------------------------------------------------------------------ bit fields

    private IEnumerable<string> BitfieldBlocks(BitfieldDef definition, LayoutOptions options, ILinkResolver links, string anchor)
    {
        var layout = _analyzer.Of(definition);
        var sentences = new List<string>
        {
            $"Bit field on {Code(definition.Base.ToString())} ({DocText.WireText(definition.Base, project, options.Base)}).",
            definition.LsbFirst ? "The first member is in the least significant bits." : "The first member is in the most significant bits.",
        };
        yield return anchor + string.Join(" ", sentences);

        var rows = new List<string[]> { new[] { "Bits", "Width", "Name", "Type", "Notes" } };
        foreach (var row in layout.Rows)
        {
            var bits = row.High == row.Low ? row.High.ToString(CultureInfo.InvariantCulture) : $"{row.High.ToString(CultureInfo.InvariantCulture)}..{row.Low.ToString(CultureInfo.InvariantCulture)}";
            var width = row.Width.ToString(CultureInfo.InvariantCulture);
            if (row.Member is not { } member)
            {
                rows.Add([bits, width, row.Name, "", ""]);
                continue;
            }

            var name = options.Names == NameStyle.Title && !string.IsNullOrWhiteSpace(member.Title) ? MarkdownEscape.Cell(member.Title) : Code(member.Name, true);
            rows.Add([bits, width, name, MemberType(member, options, links), MarkdownEscape.Cell(Describe(member.Doc, member.Title, options))]);
        }

        yield return Table(rows, [true, true, false, false, false]);
    }

    private string MemberType(BitFieldMember member, LayoutOptions options, ILinkResolver links) => member.Type switch
    {
        null => Code(member.Signed ? "signed" : "unsigned", true),
        "bool" => Code("bool", true),
        var name => TypeCell(new NamedRef(name), options, links),
    };

    // ------------------------------------------------------------------ variants

    private IEnumerable<string> VariantBlocks(VariantDef definition, LayoutOptions options, ILinkResolver links, string anchor)
    {
        var layout = _analyzer.Of(definition);
        var sentences = new List<string> { layout.Unit == LayoutUnit.Bits ? "Variant made of bits, most significant bit first." : "Variant." };
        if (layout.TagSize is { } tagSize && definition.Tag != null)
        {
            var tagType = TypeCell(definition.Tag, options, links, cell: false);
            var detail = definition.Tag is PrimitiveRef tagPrimitive && layout.Unit == LayoutUnit.Bytes
                ? DocText.WireText(tagPrimitive, project, options.Base)
                : DocText.SizeText(tagSize, layout.Unit, options.Base);
            sentences.Add($"Tag: {tagType} ({detail}).");
        }
        else
        {
            sentences.Add("The tag is not stored in the variant: the field that uses it gives it.");
        }

        sentences.Add($"Size: {DocText.SizeText(layout.Total, layout.Unit, options.Base)}.");
        // A tag that is a plain number says its byte order in the tag sentence already.
        if (layout.Unit == LayoutUnit.Bytes &&
            (definition.Cases.Any(c => c.Type != null && DocText.HasMultiByteNumber(c.Type, project)) ||
             definition.Tag is { } and not PrimitiveRef && layout.TagSize != null && DocText.HasMultiByteNumber(definition.Tag, project)))
            sentences.Add(DocText.ByteOrder(project.Defaults.Endian));
        // The total has the tag, the sizes of the cases do not: say so, or the two look as if they disagreed.
        if (layout.TagSize != null && definition.Tag != null && layout.Cases.Count > 0) sentences.Add("The sizes of the cases do not include the tag.");
        yield return anchor + string.Join(" ", sentences);

        if (layout.UsedBy.Count > 0)
        {
            var uses = layout.UsedBy.Select(u => $"{Code(u.Owner.QualifiedName + "." + u.Field.Name)} (tag: {Code(u.Tag)})");
            yield return $"Used by {string.Join(", ", uses)}." +
                         (definition.Tag != null ? " There the field gives the tag, and the tag of the variant is not stored." : "");
        }

        if (layout.Cases.Count == 0)
        {
            yield return "It has no cases.";
            yield break;
        }

        var weighted = layout.Cases.Any(c => c.Case.Weight != null);
        var header = new List<string> { "Tag", "Case", "Type", layout.Unit == LayoutUnit.Bits ? "Bits" : "Size" };
        if (weighted) header.Add("Weight");
        header.Add("Notes");
        var rows = new List<string[]> { header.ToArray() };
        foreach (var row in layout.Cases)
        {
            var cells = new List<string>
            {
                Code(TagText(definition, row.Case), true),
                options.Names == NameStyle.Title && !string.IsNullOrWhiteSpace(row.Case.Title) ? MarkdownEscape.Cell(row.Case.Title) : Code(row.Case.Name, true),
                row.Case.Type == null ? "-" : TypeCell(row.Case.Type, options, links),
                row.Size.PlainText(options.Base),
            };
            if (weighted) cells.Add(row.Case.Weight == null ? "" : Code(row.Case.Weight, true));
            cells.Add(MarkdownEscape.Cell(Describe(row.Case.Doc, row.Case.Title, options)));
            rows.Add(cells.ToArray());
        }

        var right = header.Select(h => h == "Size" || h == "Bits").ToArray();
        yield return Table(rows, right);

        if (options.Cases != CaseMode.Expand) yield break;
        var expanded = new Dictionary<StructDef, string>(ReferenceEqualityComparer.Instance);
        foreach (var row in layout.Cases)
        {
            if (DocText.PayloadStruct(row.Case.Type, project) is not { } payload) continue;
            var heading = new string('#', Math.Clamp(options.Level + 1, 1, 6)) + $" Case {Code(row.Case.Name)} (tag {TagText(definition, row.Case)})";
            if (expanded.TryGetValue(payload, out var first))
            {
                yield return heading + $"\n\nSame as case {Code(first)}.";
                continue;
            }

            expanded[payload] = row.Case.Name;
            var rowsOfPayload = ExpandedRows(definition, layout, row.Case, payload, options);
            yield return heading + "\n\n" + (rowsOfPayload.Count == 0 ? "It has no fields." : WithOffsets(rowsOfPayload, "the case", layout.Unit, payload, options, links));
        }
    }

    /// <summary>
    /// The rows of the payload of a case, from the start of the case: with a tag in front of the payload, its row first and the
    /// others behind it.
    /// </summary>
    private List<TableRow> ExpandedRows(VariantDef variant, VariantLayout layout, VariantCase variantCase, StructDef payload, LayoutOptions options)
    {
        var rows = _analyzer.Of(payload).Rows.Where(r => !options.Hide.Contains(r.Name)).Select(r => new TableRow(r)).ToList();
        if (layout.TagSize is not { } tag || variant.Tag == null) return rows;

        var tagRow = new LayoutRow("(tag)", null, variant.Tag, null, 0, null, 0, tag, false, null, false, RowKind.Synthetic, SyntheticRole.Tag);
        var shifted = rows.Select(r => new TableRow(Shift(r.Row, tag)));
        return [new TableRow(tagRow, $"Always {Code(TagText(variant, variantCase), true)}."), .. shifted];
    }

    /// <summary>A row of a payload that starts behind a tag of the given size.</summary>
    private static LayoutRow Shift(LayoutRow row, SizeRange tag)
    {
        if (row.Offset is not { } offset) return row;
        return tag.IsExact
            ? row with { Offset = offset + tag.Min }
            : row with { Offset = null, After = "(tag)", AfterDistance = offset };
    }

    /// <summary>The tag of a case as written: <c>3</c>, <c>0x03</c>, the name of the enum member, <c>"text"</c>, <c>0b01</c> for bits.</summary>
    private string TagText(VariantDef variant, VariantCase variantCase)
    {
        if (variantCase.TagMember != null)
            return IsStringTag(variant) ? DocText.Quoted(variantCase.TagMember) : variantCase.TagMember;
        if (variantCase.TagValue is not { } value) return "-";
        if (variant.Tag is BitIntRef { LiteralWidth: { } width })
            return "0b" + Convert.ToString(value, 2).PadLeft((int)Math.Clamp(width, 0, 64), '0');
        return LayoutNumbers.Format(value, variantCase.TagBase);
    }

    // ------------------------------------------------------------------ aliases

    private IEnumerable<string> AliasBlocks(AliasDef definition, LayoutOptions options, ILinkResolver links, string anchor)
    {
        var layout = _analyzer.Of(definition);
        var sentences = new List<string>
        {
            $"Alias of {TypeCell(definition.Target, options, links, cell: false)}.",
            $"Size: {DocText.SizeText(layout.Size, layout.Unit, options.Base)}.",
        };
        if (layout.Unit == LayoutUnit.Bytes && DocText.HasMultiByteNumber(definition.Target, project))
            sentences.Add(DocText.ByteOrder(project.Defaults.Endian));
        sentences.AddRange(DocText.Remarks(definition.Target, null, project, false));
        yield return anchor + string.Join(" ", sentences);

        if (layout.Rows.Count == 0 || options.Alias == AliasMode.Paragraph) yield break;
        var rows = layout.Rows.Select(r => new TableRow(r)).ToList();
        yield return WithOffsets(rows, "the value", layout.Unit, null, options, links);
    }
}
