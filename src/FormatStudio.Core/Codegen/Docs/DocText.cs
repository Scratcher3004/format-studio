using System.Globalization;
using System.Text.Json.Nodes;
using FormatStudio.Dsl;
using FormatStudio.Layout;
using FormatStudio.Model;
using FormatStudio.Projects;
using FormatStudio.Simulation;

namespace FormatStudio.Codegen.Docs;

/// <summary>
/// The English sentences of the layout documents, all in one place. The text is plain ASCII; what the sentences say about a field is
/// worked out from the definition alone, in a fixed order, so that a document is the same on every run. The sentences have markdown
/// in them: code in code spans, which <c>cell</c> says to escape for a table cell.
/// </summary>
public static class DocText
{
    private static string Invariant(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Code(string text, bool cell) => MarkdownEscape.CodeSpan(text, cell);

    // ------------------------------------------------------------------ sizes and facts

    /// <summary>A count with its unit: <c>1 byte</c>, <c>32 bytes</c>, <c>1 bit</c>.</summary>
    public static string Count(long count, LayoutUnit unit, NumberBase numberBase = NumberBase.Decimal) =>
        LayoutNumbers.Format(count, numberBase) + (count == 1 ? unit == LayoutUnit.Bits ? " bit" : " byte" : unit == LayoutUnit.Bits ? " bits" : " bytes");

    /// <summary>A size in a sentence: <c>32 bytes</c>, <c>4 to 40 bytes</c>, <c>16 or more bytes</c>.</summary>
    public static string SizeText(SizeRange size, LayoutUnit unit, NumberBase numberBase = NumberBase.Decimal)
    {
        var word = unit == LayoutUnit.Bits ? "bits" : "bytes";
        if (size.IsSaturated) return "too large to count";
        if (size.Max == size.Min) return Count(size.Min, unit, numberBase);
        if (size.Max is { } max) return $"{LayoutNumbers.Format(size.Min, numberBase)} to {LayoutNumbers.Format(max, numberBase)} {word}";
        return $"{LayoutNumbers.Format(size.Min, numberBase)} or more {word}";
    }

    /// <summary>Says what the offsets of a table count from, so that nobody reads them as offsets in a file: <c>Offsets are counted from the start of the structure.</c></summary>
    public static string OffsetsFrom(string start, LayoutUnit unit) =>
        $"{(unit == LayoutUnit.Bits ? "Bit offsets" : "Offsets")} are counted from the start of {start}.";

    public static string ByteOrder(Endian endian) => $"Byte order: {(endian == Endian.Big ? "big" : "little")} endian.";

    /// <summary>How the integer or float is written: the size, and the byte order when there is more than one byte.</summary>
    public static string WireText(PrimitiveRef primitive, FormatProject project, NumberBase numberBase)
    {
        var size = SizeText(Primitives.IsVariable(primitive.Kind) ? SizeRange.Between(1, Primitives.Bits(primitive.Kind) <= 32 ? 5 : 10) : SizeRange.Exact(Primitives.MinWireSize(primitive.Kind)),
            LayoutUnit.Bytes, numberBase);
        return Primitives.HasEndian(primitive.Kind) ? $"{size}, {((primitive.Endian ?? project.Defaults.Endian) == Endian.Big ? "big" : "little")} endian" : size;
    }

    /// <summary>Whether the number has more than one byte and takes its byte order from the project (<c>u32le</c> says it itself).</summary>
    private static bool UsesDefaultEndian(PrimitiveRef primitive) => primitive.Endian == null && Primitives.HasEndian(primitive.Kind);

    /// <summary>
    /// Whether the type has a number of more than one byte that takes its byte order from the project, so that the reader needs
    /// to know it: the number itself, an array, map, optional or sized region of it, and the length prefix of a string, bytes,
    /// array or map (the default prefix is a number too). Other definitions the type names tell their byte order themselves.
    /// </summary>
    public static bool HasMultiByteNumber(TypeRef type, FormatProject project) =>
        HasMultiByteNumber(type, project, new HashSet<AliasDef>(ReferenceEqualityComparer.Instance));

    /// <param name="seen">The aliases looked into already. A type that contains itself through aliases (which no validator rules out) is not looked into twice.</param>
    private static bool HasMultiByteNumber(TypeRef type, FormatProject project, HashSet<AliasDef> seen)
    {
        switch (type)
        {
            case PrimitiveRef primitive:
                return UsesDefaultEndian(primitive);
            case FixedPointRef fixedPoint:
                return UsesDefaultEndian(fixedPoint.Base);
            case StringRef str:
                return HasDefaultPrefix(str.Length, project);
            case BytesRef bytes:
                return HasDefaultPrefix(bytes.Length, project);
            case ArrayRef array:
                return HasDefaultPrefix(array.Length, project) || HasMultiByteNumber(array.Element, project, seen);
            case MapRef map:
                return HasDefaultPrefix(map.Length, project) || HasMultiByteNumber(map.Key, project, seen) || HasMultiByteNumber(map.Value, project, seen);
            case OptionalRef optional:
                return HasMultiByteNumber(optional.Inner, project, seen);
            case SizedRef sized:
                return HasDefaultPrefix(sized.Length, project) || HasMultiByteNumber(sized.Inner, project, seen);
            case NamedRef { As: null, Tag: null } named when project.Find(named.Name) is AliasDef alias:
                // Every alias is looked at once: what it says about a number is the same wherever it is used.
                return seen.Add(alias) && HasMultiByteNumber(alias.Target, project, seen);
            case NamedRef named:
                return project.Find(named.Name) switch
                {
                    EnumDef enumDef => UsesDefaultEndian(named.As ?? enumDef.Type),
                    BitfieldDef bitfield => UsesDefaultEndian(bitfield.Base),
                    _ => false,
                };
            default:
                return false;
        }
    }

    /// <summary>
    /// The type with its aliases followed. A definition that is wrong (an alias that contains itself) is shown as it is written,
    /// so that a document can be made while a project is being edited.
    /// </summary>
    public static TypeRef Unalias(TypeRef type, FormatProject project)
    {
        try
        {
            return project.Unalias(type);
        }
        catch (FormatDefinitionException)
        {
            return type;
        }
    }

    /// <summary>The struct a case of a variant holds, also when it is named through aliases; null for anything else.</summary>
    public static StructDef? PayloadStruct(TypeRef? type, FormatProject project) =>
        type != null && Unalias(type, project) is NamedRef named ? project.Find(named.Name) as StructDef : null;

    /// <summary>Whether the length is a number in front of the value, one that is written the way the project says.</summary>
    private static bool HasDefaultPrefix(LengthSpec length, FormatProject project) =>
        length.Kind is LengthKind.Default or LengthKind.Prefix && UsesDefaultEndian(length.Prefix ?? project.Defaults.Length);

    // ------------------------------------------------------------------ notes of a field

    /// <summary>
    /// The notes of a struct field, the sentences in the order of the catalogue: the description, the condition, what is fixed or
    /// calculated, the range and the counts, and what the type needs said. A field with no <c>doc</c> says its <c>title</c> when
    /// <paramref name="titleAsDescription"/> is set (the title is not already the name).
    /// </summary>
    public static string FieldNotes(FieldDef field, StructDef owner, FormatProject project, bool titleAsDescription = false)
    {
        var parts = new List<string>();
        var doc = MarkdownEscape.Normalize(field.Doc);
        if (doc.Length == 0 && titleAsDescription) doc = MarkdownEscape.Normalize(field.Title);
        if (doc.Length > 0) parts.Add(MarkdownEscape.Cell(doc));
        if (field.If != null) parts.Add($"Only present if {Code(field.If, true)}.");
        if (field.Const != null) parts.Add($"Always {Code(ConstText(field, project), true)}.");
        if (field.Computed != null) parts.Add($"Computed: {Code(field.Computed, true)}.");
        if (field.Virtual) parts.Add("Not stored.");
        if (field.Verify is { } verify && verify != PaddingCheck.Ignore)
            parts.Add($"Checked when reading: a mismatch is {(verify == PaddingCheck.Strict ? "an error" : "a warning")}.");
        parts.AddRange(Bounds(field));
        parts.AddRange(Remarks(field.Type, owner, project, true));
        // A description without a full stop would run into the sentence after it.
        if (doc.Length > 0 && parts.Count > 1 && !".!?:;".Contains(doc[^1])) parts[0] += EndsWithOpenBackslash(parts[0]) ? "\\." : ".";
        return string.Join(" ", parts);
    }

    /// <summary>
    /// Whether the text ends in an odd run of backslashes: the last one would escape the character that comes next (a full stop
    /// that is added after a description would swallow the author's backslash), so it gets a backslash of its own.
    /// </summary>
    private static bool EndsWithOpenBackslash(string text)
    {
        var run = 0;
        while (run < text.Length && text[text.Length - 1 - run] == '\\') run++;
        return run % 2 == 1;
    }

    /// <summary>The value of a <c>const</c> field as written: numbers in their base, names of enum members as they are, text quoted.</summary>
    public static string ConstText(FieldDef field, FormatProject project)
    {
        var value = field.Const!;
        if (value is JsonValue json)
        {
            if (json.TryGetValue<string>(out var text))
                return Unalias(field.Type, project) is NamedRef named && project.Find(named.Name) is EnumDef ? text : Quoted(text);
            if (json.TryGetValue<long>(out var integer)) return LayoutNumbers.Format(integer, field.ConstBase);
            if (json.TryGetValue<ulong>(out var large)) return LayoutNumbers.Format(large, field.ConstBase);
            if (json.TryGetValue<decimal>(out var number)) return LayoutNumbers.Format(number, field.ConstBase);
        }

        return value.ToJsonString();
    }

    private static IEnumerable<string> Bounds(FieldDef field)
    {
        if (field.Min is { } min && field.Max is { } max)
            yield return $"Range: {LayoutNumbers.Format(min, field.MinBase)} to {LayoutNumbers.Format(max, field.MaxBase)}.";
        else if (field.Min is { } least) yield return $"At least {LayoutNumbers.Format(least, field.MinBase)}.";
        else if (field.Max is { } most) yield return $"At most {LayoutNumbers.Format(most, field.MaxBase)}.";

        if (field.MinItems is { } minItems) yield return $"At least {Invariant(minItems)} {(minItems == 1 ? "item" : "items")}.";
        if (field.MaxItems is { } maxItems) yield return $"At most {Invariant(maxItems)} {(maxItems == 1 ? "item" : "items")}.";
        if (field.Type is StringRef { Max: { } characters }) yield return $"At most {Invariant(characters)} {(characters == 1 ? "character" : "characters")}.";
    }

    /// <summary>What a type has to say about itself: a presence byte, padding, the end of a list, the tag that chooses a case.</summary>
    public static IEnumerable<string> Remarks(TypeRef type, StructDef? owner, FormatProject project, bool cell)
    {
        switch (type)
        {
            case OptionalRef optional:
                // Optionals inside each other (T??) have a presence byte each: one sentence says so, not one per level.
                var levels = 1;
                var innermost = optional.Inner;
                while (innermost is OptionalRef nested)
                {
                    levels++;
                    innermost = nested.Inner;
                }

                yield return levels == 1
                    ? $"A presence byte ({Code("bool", cell)}) comes first."
                    : $"A presence byte ({Code("bool", cell)}) comes first for each of the {Invariant(levels)} nested optional levels.";
                foreach (var remark in Remarks(innermost, owner, project, cell)) yield return remark;
                break;
            case SizedRef sized:
                if (sized.Fill != null)
                {
                    yield return sized.Fill == "00"
                        ? "The rest of the region is filled with zero bytes."
                        : $"The rest of the region is filled with {Code("0x" + sized.Fill, cell)}.";
                    yield return CheckSentence(sized.Check ?? project.Defaults.Check, "bytes", plural: true);
                }

                foreach (var remark in Remarks(sized.Inner, owner, project, cell)) yield return remark;
                break;
            case BitRegionRef region:
                yield return "Bit stream, most significant bit first. The last byte is padded with the leading bits of " +
                             $"{Code("0x" + region.Fill.ToString("x2", CultureInfo.InvariantCulture), cell)}." +
                             (region.Always ? " A stream that ends on a byte boundary is followed by a whole padding byte." : "");
                yield return CheckSentence(region.Check ?? project.Defaults.Check, "padding", plural: false);
                foreach (var remark in Remarks(region.Inner, owner, project, cell)) yield return remark;
                break;
            case AlignRef align:
                yield return $"Padding up to a multiple of {Invariant(align.To)} bytes, counted from the start of " +
                             $"{Code(align.From ?? owner?.Name ?? "the structure", cell)}.";
                yield return align.Fill == null || align.Fill == "00" ? "The padding is zero bytes." : $"The padding is {Code("0x" + align.Fill, cell)}.";
                yield return CheckSentence(align.Check ?? project.Defaults.Check, "bytes", plural: true);
                if (align.Max is { } max) yield return $"At most {Invariant(max)} bytes before the padding.";
                break;
            case StringRef { Padding: StringPadding.Padded } padded:
                yield return $"Padded with {PadText(padded.Pad, cell)} up to the length.";
                break;
            case StringRef { Padding: StringPadding.Terminated }:
                yield return "Ends at the first NUL; the rest of the field is zero.";
                break;
            case ArrayRef array:
                if (array.Length.Kind == LengthKind.Until)
                    yield return $"Elements follow until one satisfies {Code(array.Length.Expression!, cell)} (it is included).";
                else if (array.Length.Kind == LengthKind.Total)
                    yield return $"Elements follow until their weights add up to {Code(array.Length.Expression!, cell)}.";
                foreach (var remark in Remarks(array.Element, owner, project, cell)) yield return remark;
                break;
            case MapRef map:
                foreach (var remark in Remarks(map.Key, owner, project, cell)) yield return remark;
                foreach (var remark in Remarks(map.Value, owner, project, cell)) yield return remark;
                break;
            case NamedRef { Tag: { } tag }:
                yield return $"The case is chosen by {Code(tag, cell)}.";
                break;
            case NativeRef:
                yield return "Native type.";
                break;
        }
    }

    /// <summary>Text in double quotes, with the backslash and the quote escaped.</summary>
    public static string Quoted(string text) => "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    private static string PadText(char pad, bool cell) => pad switch
    {
        '\0' => "zero bytes",
        ' ' => "spaces",
        _ when char.IsWhiteSpace(pad) || char.IsControl(pad) => Code(DocTypeText.PadName(pad), cell),
        _ => Code(pad.ToString(), cell),
    };

    /// <summary>What happens to padding that isn't what a writer writes, as a sentence about the <paramref name="noun"/>.</summary>
    public static string CheckSentence(PaddingCheck check, string noun, bool plural) => check switch
    {
        PaddingCheck.Strict => $"Other {noun} {(plural ? "are" : "is")} an error.",
        PaddingCheck.Warn => $"Other {noun} {(plural ? "are" : "is")} a warning.",
        _ => $"Other {noun} {(plural ? "are" : "is")} ignored.",
    };

    // ------------------------------------------------------------------ synthetic rows

    public static string EncodingText(StringEncoding encoding) => encoding switch
    {
        StringEncoding.Ascii => "ASCII",
        StringEncoding.Utf8 => "UTF-8",
        StringEncoding.Mutf8 => "modified UTF-8",
        StringEncoding.Latin1 => "Latin-1",
        StringEncoding.Utf16Le => "UTF-16 little endian",
        _ => "UTF-16 big endian",
    };

    /// <summary>The notes of a part of a string, bytes or sized region that has no field of its own (see <see cref="LayoutRow.Role"/>).</summary>
    public static string SyntheticNotes(LayoutRow row, FormatProject project, bool cell = true)
    {
        switch (row.Role)
        {
            // The limit is the one of the size cells: what `max`, the length prefix and the sized region allow together.
            case SyntheticRole.Length when row.Type is StringRef:
                return "Number of bytes of the string." + (row.Limit is { } most ? $" At most {Invariant(most)}." : "");
            case SyntheticRole.Length:
                return "Number of bytes." + (row.Limit is { } limit ? $" At most {Invariant(limit)}." : "");
            case SyntheticRole.Characters when row.Type is StringRef str:
            {
                var encoding = EncodingText(str.Encoding ?? project.Defaults.String);
                return $"The characters of the string, in {encoding}." + (str.Max is { } max ? $" At most {Invariant(max)} {(max == 1 ? "character" : "characters")}." : "");
            }
            case SyntheticRole.Content:
                return "The bytes.";
            case SyntheticRole.Fill when row.Type is SizedRef sized:
                return (sized.Fill == "00" ? "The rest of the region is filled with zero bytes." : $"The rest of the region is filled with {Code("0x" + sized.Fill, cell)}.") +
                       " " + CheckSentence(sized.Check ?? project.Defaults.Check, "bytes", plural: true);
            default:
                return "";
        }
    }
}
