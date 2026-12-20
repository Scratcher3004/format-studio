using System.Globalization;
using FormatStudio.Dsl;
using FormatStudio.Model;
using FormatStudio.Projects;

namespace FormatStudio.Codegen.Docs;

/// <summary>A piece of the text of a type: code, or the name of a definition that a document can link to.</summary>
/// <param name="Definition">The definition the text names, or null for other text.</param>
public readonly record struct TypeSegment(string Text, TypeDef? Definition = null);

/// <summary>Where a document can find the definition of a type: a link, or null when no document has it.</summary>
public interface ILinkResolver
{
    /// <summary>The target of a link to the definition (<c>#fs-Chunk</c>, <c>Other.md#fs-Chunk</c>), or null when it isn't documented.</summary>
    string? LinkTo(TypeDef definition);
}

/// <summary>A resolver that links nothing: every type is plain code.</summary>
public sealed class NoLinks : ILinkResolver
{
    public static NoLinks Instance { get; } = new();

    public string? LinkTo(TypeDef definition) => null;
}

/// <summary>The anchors of definitions in documents.</summary>
public static class DocAnchors
{
    /// <summary>The id of the anchor of a definition: <c>fs-Name</c>, <c>fs-Library-Name</c> (identifiers have no <c>-</c>, so ids don't clash).</summary>
    public static string Id(TypeDef definition) => "fs-" + definition.QualifiedName.Replace('.', '-');

    /// <summary>The anchor element, which markdown renderers pass through.</summary>
    public static string Element(TypeDef definition) => $"<a id=\"{Id(definition)}\"></a>";
}

/// <summary>
/// A type expression as the Type column of a layout table shows it: <c>i32</c>, <c>string(ascii, 16)</c>, <c>sized(T, 8)</c>,
/// <c>uint(3, excess 4)</c>, <c>map&lt;K, V&gt;[len]</c>, <c>T[count]</c>, <c>T?</c>. Names of definitions are separate segments, so that a document
/// can link them. An argument or expression of more than 40 characters is replaced by <c>...</c>.
/// </summary>
public static class DocTypeText
{
    public const int MaxArgument = 40;

    public static IReadOnlyList<TypeSegment> Of(TypeRef type, FormatProject project, bool full = false)
    {
        var segments = new List<TypeSegment>();
        Write(type, project, full, segments);
        return segments;
    }

    /// <summary>The text of the type without links.</summary>
    public static string Plain(TypeRef type, FormatProject project, bool full = false) =>
        string.Concat(Of(type, project, full).Select(s => s.Text));

    /// <summary>An argument or expression as the Type column shows it.</summary>
    public static string Shorten(string text, bool full)
    {
        text = text.Trim();
        return full || text.Length <= MaxArgument ? text : "...";
    }

    private static void Add(List<TypeSegment> segments, string text)
    {
        if (text.Length == 0) return;
        if (segments.Count > 0 && segments[^1].Definition == null)
            segments[^1] = new TypeSegment(segments[^1].Text + text);
        else
            segments.Add(new TypeSegment(text));
    }

    private static void Write(TypeRef type, FormatProject project, bool full, List<TypeSegment> segments)
    {
        switch (type)
        {
            case PrimitiveRef primitive:
                Add(segments, primitive.ToString());
                break;
            case FixedPointRef fixedPoint:
                Add(segments, $"fixed({fixedPoint.Base}, {fixedPoint.FractionBits.ToString(CultureInfo.InvariantCulture)})");
                break;
            case StringRef str:
                Add(segments, StringText(str, full));
                break;
            case BytesRef bytes:
                Add(segments, bytes.Length.Kind == LengthKind.Default ? "bytes" : $"bytes[{LengthText(bytes.Length, full)}]");
                break;
            case ArrayRef array:
                Write(array.Element, project, full, segments);
                Add(segments, $"[{LengthText(array.Length, full)}]");
                break;
            case MapRef map:
                Add(segments, "map<");
                Write(map.Key, project, full, segments);
                Add(segments, ", ");
                Write(map.Value, project, full, segments);
                Add(segments, $">[{LengthText(map.Length, full)}]");
                break;
            case OptionalRef optional:
                Write(optional.Inner, project, full, segments);
                Add(segments, "?");
                break;
            case SizedRef sized:
                Add(segments, "sized(");
                Write(sized.Inner, project, full, segments);
                Add(segments, sized.Length.Kind == LengthKind.Default ? ")" : $", {LengthText(sized.Length, full)})");
                break;
            case AlignRef align:
                Add(segments, $"align({align.To.ToString(CultureInfo.InvariantCulture)}" + (align.From != null ? $", from {align.From}" : "") + ")");
                break;
            case BitRef:
                Add(segments, "bit");
                break;
            case BitIntRef bits:
                Add(segments, $"{(bits.Signed ? "int" : "uint")}({Shorten(bits.WidthExpr, full)}" +
                              (bits.Excess != 0 ? $", excess {bits.Excess.ToString(CultureInfo.InvariantCulture)})" : ")"));
                break;
            case BitVarRef bitVar:
                Add(segments, $"bitvar({bitVar.Group.ToString(CultureInfo.InvariantCulture)}" +
                              (bitVar.Max != BitVarRef.DefaultMax ? $", max {bitVar.Max.ToString(CultureInfo.InvariantCulture)})" : ")"));
                break;
            case BitRegionRef region:
                Add(segments, "bits(");
                Write(region.Inner, project, full, segments);
                Add(segments, ")");
                break;
            case NativeRef native:
                Add(segments, native.Args.Count == 0 ? native.Name : $"{native.Name}({string.Join(", ", native.Args.Select(a => Shorten(a, full)))})");
                break;
            case NamedRef named:
                WriteNamed(named, project, full, segments);
                break;
            default:
                Add(segments, type.ToString());
                break;
        }
    }

    private static void WriteNamed(NamedRef named, FormatProject project, bool full, List<TypeSegment> segments)
    {
        var definition = project.Find(named.Name);
        if (definition != null) segments.Add(new TypeSegment(definition.QualifiedName, definition));
        else Add(segments, named.Name);
        var parts = named.Arguments.Select(a => Shorten(a, full)).ToList();
        if (named.As != null) parts.Add($"as {named.As}");
        if (parts.Count > 0) Add(segments, $"({string.Join(", ", parts)})");
    }

    private static string LengthText(LengthSpec length, bool full) => length.Kind switch
    {
        LengthKind.Default => "",
        LengthKind.Fixed => length.Fixed.ToString(CultureInfo.InvariantCulture),
        LengthKind.Prefix => length.Prefix!.ToString(),
        LengthKind.Expression => Shorten(length.Expression!, full),
        LengthKind.Eof => "eof",
        LengthKind.Zero => "zero",
        LengthKind.Until => "until " + Shorten(length.Expression!, full),
        _ => "total " + Shorten(length.Expression!, full),
    };

    /// <summary>The pad character of a string as a reader can see it: <c>zero</c>, <c>space</c>, <c>0x09</c> for the others that can't be seen, else the character.</summary>
    public static string PadName(char pad) => pad switch
    {
        '\0' => "zero",
        ' ' => "space",
        _ when char.IsWhiteSpace(pad) || char.IsControl(pad) => "0x" + ((int)pad).ToString("x2", CultureInfo.InvariantCulture),
        _ => pad.ToString(),
    };

    private static string StringText(StringRef str, bool full)
    {
        var parts = new List<string>();
        if (str.Encoding is { } encoding) parts.Add(TypeExpressions.EncodingName(encoding));
        if (str.Length.Kind != LengthKind.Default) parts.Add(LengthText(str.Length, full));
        if (str.Padding != StringPadding.None) parts.Add("pad " + (str.Padding == StringPadding.Padded ? PadName(str.Pad) : TypeExpressions.FormatPad(str.Padding, str.Pad)));
        if (str.Check is { } check) parts.Add("check " + TypeExpressions.CheckName(check));
        if (str.Max is { } max) parts.Add("max " + max.ToString(CultureInfo.InvariantCulture));
        return parts.Count == 0 ? "string" : $"string({string.Join(", ", parts)})";
    }
}
