using FormatStudio.Model;

namespace FormatStudio.Layout;

public enum RowKind
{
    /// <summary>A field with a value on the wire.</summary>
    Field,
    /// <summary>A virtual field: only a calculated value, nothing on the wire.</summary>
    Virtual,
    /// <summary>An align field: padding.</summary>
    Align,
    /// <summary>A part of a type that has no field of its own, e.g. the length byte of a string (see <see cref="SyntheticRole"/>).</summary>
    Synthetic,
}

/// <summary>What a <see cref="RowKind.Synthetic"/> row stands for.</summary>
public enum SyntheticRole
{
    None,
    /// <summary>The length prefix of a string or of bytes.</summary>
    Length,
    /// <summary>The characters of a string.</summary>
    Characters,
    /// <summary>The bytes of a byte string.</summary>
    Content,
    /// <summary>The fill after the value of a sized region.</summary>
    Fill,
    /// <summary>The tag of a variant, in front of the payload of a case (documents only).</summary>
    Tag,
}

/// <summary>
/// One line of a structure's layout. <see cref="Offset"/> is from the start of the structure, in its <see cref="LayoutUnit"/>;
/// it is null when it isn't the same in every value: <see cref="After"/> is then the row after which this one starts, plus
/// <see cref="AfterDistance"/>.
/// </summary>
/// <param name="Name">The field's name, or <c>(length)</c> and the like for synthetic rows.</param>
/// <param name="Field">The field; null for synthetic rows.</param>
/// <param name="Type">The type of the row. For synthetic rows the string, bytes or sized region the row is a part of.</param>
/// <param name="Link">The definition the row's type names directly, to link to.</param>
/// <param name="Offset">Where the row starts, or null when that depends on the value.</param>
/// <param name="After">The name of the row after which this one starts, when <paramref name="Offset"/> is null.</param>
/// <param name="AfterDistance">The exact size of the rows between <paramref name="After"/> and this one.</param>
/// <param name="Size">The size when the row is present.</param>
/// <param name="Conditional">Whether the row is only there under a condition (<paramref name="If"/>).</param>
/// <param name="Limit">
/// For a <see cref="SyntheticRole.Length"/> row: the most bytes the content can take, as the analyzer works it out (the limit
/// of <c>max</c>, what the length prefix can hold and what a sized region leaves), or null when there is no limit.
/// </param>
public sealed record LayoutRow(string Name, FieldDef? Field, TypeRef? Type, TypeDef? Link, long? Offset, string? After, long AfterDistance,
    SizeRange Size, bool Conditional, string? If, bool Virtual, RowKind Kind, SyntheticRole Role = SyntheticRole.None, long? Limit = null);

/// <summary>The layout of a struct or packet.</summary>
/// <param name="Total">The size of the whole: rows under a condition count as <c>0..max</c>.</param>
public sealed record StructLayout(StructDef Definition, LayoutUnit Unit, IReadOnlyList<LayoutRow> Rows, SizeRange Total);

/// <summary>The layout of an enum: its wire type and size.</summary>
public sealed record EnumLayout(EnumDef Definition, PrimitiveRef Wire, SizeRange Size);

/// <param name="Name">The member's name, or <c>(unused)</c> for bits that no member has.</param>
/// <param name="Member">The member; null for unused bits.</param>
/// <param name="High">The most significant bit of the member, counted from 0 at the least significant bit of the stored integer.</param>
/// <param name="Low">The least significant bit.</param>
public sealed record BitfieldRow(string Name, BitFieldMember? Member, int High, int Low)
{
    public int Width => High - Low + 1;
}

/// <summary>The layout of a bit field: the rows from the most significant bit down, gaps included.</summary>
public sealed record BitfieldLayout(BitfieldDef Definition, SizeRange Size, int BaseBits, IReadOnlyList<BitfieldRow> Rows);

/// <param name="Case">The case.</param>
/// <param name="Size">The size of its payload (0 without).</param>
/// <param name="Link">The definition the payload names directly.</param>
public sealed record VariantCaseRow(VariantCase Case, SizeRange Size, TypeDef? Link);

/// <summary>A field that gives the tag of a variant (<c>{type: X, tag: kind}</c>).</summary>
public sealed record VariantUse(TypeDef Owner, FieldDef Field, string Tag);

/// <param name="TagSize">The size of the tag read before the case; null when the field using the variant gives the tag.</param>
/// <param name="Total">The tag and the largest and smallest case.</param>
/// <param name="UsedBy">The fields with an external tag that use the variant, ordered by owner and field.</param>
/// <param name="Payload">The smallest range that holds every case (what a field with a tag of its own takes, without the tag of the variant).</param>
public sealed record VariantLayout(VariantDef Definition, LayoutUnit Unit, SizeRange? TagSize, IReadOnlyList<VariantCaseRow> Cases, SizeRange Total,
    IReadOnlyList<VariantUse> UsedBy, SizeRange Payload);

/// <summary>The layout of an alias: the size of its target and, for strings and the like, the parts it is made of.</summary>
public sealed record AliasLayout(AliasDef Definition, LayoutUnit Unit, SizeRange Size, IReadOnlyList<LayoutRow> Rows);
