namespace FormatStudio.Model;

public enum Endian
{
    Little,
    Big,
}

public enum PrimitiveKind
{
    Bool,
    U8,
    I8,
    U16,
    I16,
    /// <summary>Three bytes, unsigned.</summary>
    U24,
    /// <summary>Three bytes, two's complement.</summary>
    I24,
    U32,
    I32,
    /// <summary>Five bytes, unsigned.</summary>
    U40,
    /// <summary>Five bytes, two's complement.</summary>
    I40,
    U64,
    I64,
    /// <summary>IEEE 754 half precision.</summary>
    F16,
    F32,
    F64,
    /// <summary>Unsigned LEB128, at most 5 bytes.</summary>
    VarUInt32,
    /// <summary>Unsigned LEB128, at most 10 bytes.</summary>
    VarUInt64,
    /// <summary>Two's complement LEB128 of a 32-bit value (Java VarInt).</summary>
    VarInt32,
    /// <summary>Two's complement LEB128 of a 64-bit value (Java VarLong).</summary>
    VarInt64,
    /// <summary>Zigzag-encoded LEB128 of a signed 32-bit value (Bedrock varint).</summary>
    ZigZag32,
    /// <summary>Zigzag-encoded LEB128 of a signed 64-bit value.</summary>
    ZigZag64,
    /// <summary>16 bytes: most significant 64 bits, then least significant 64 bits, each in the given byte order.</summary>
    Uuid,
}

public static class Primitives
{
    private static readonly Dictionary<string, PrimitiveKind> Names = new(StringComparer.Ordinal)
    {
        ["bool"] = PrimitiveKind.Bool,
        ["u8"] = PrimitiveKind.U8,
        ["i8"] = PrimitiveKind.I8,
        ["u16"] = PrimitiveKind.U16,
        ["i16"] = PrimitiveKind.I16,
        ["u24"] = PrimitiveKind.U24,
        ["i24"] = PrimitiveKind.I24,
        ["u32"] = PrimitiveKind.U32,
        ["i32"] = PrimitiveKind.I32,
        ["u40"] = PrimitiveKind.U40,
        ["i40"] = PrimitiveKind.I40,
        ["u64"] = PrimitiveKind.U64,
        ["i64"] = PrimitiveKind.I64,
        ["f16"] = PrimitiveKind.F16,
        ["f32"] = PrimitiveKind.F32,
        ["f64"] = PrimitiveKind.F64,
        ["varuint32"] = PrimitiveKind.VarUInt32,
        ["varuint64"] = PrimitiveKind.VarUInt64,
        ["varint32"] = PrimitiveKind.VarInt32,
        ["varint64"] = PrimitiveKind.VarInt64,
        ["zigzag32"] = PrimitiveKind.ZigZag32,
        ["zigzag64"] = PrimitiveKind.ZigZag64,
        ["uuid"] = PrimitiveKind.Uuid,
    };

    /// <summary>Parses <c>u16</c>, <c>u16le</c>, <c>u16be</c>, <c>varuint32</c>, ...</summary>
    public static bool TryParse(string text, out PrimitiveRef primitive)
    {
        primitive = null!;
        Endian? endian = null;
        var name = text;
        if (text.EndsWith("le", StringComparison.Ordinal) && Names.ContainsKey(text[..^2]))
        {
            endian = Endian.Little;
            name = text[..^2];
        }
        else if (text.EndsWith("be", StringComparison.Ordinal) && Names.ContainsKey(text[..^2]))
        {
            endian = Endian.Big;
            name = text[..^2];
        }

        if (!Names.TryGetValue(name, out var kind)) return false;
        if (endian != null && !HasEndian(kind)) return false;
        primitive = new PrimitiveRef(kind, endian);
        return true;
    }

    public static string Name(PrimitiveKind kind) => Names.First(pair => pair.Value == kind).Key;

    public static bool HasEndian(PrimitiveKind kind) => kind is PrimitiveKind.U16 or PrimitiveKind.I16 or PrimitiveKind.U24
        or PrimitiveKind.I24 or PrimitiveKind.U32 or PrimitiveKind.I32 or PrimitiveKind.U40 or PrimitiveKind.I40
        or PrimitiveKind.U64 or PrimitiveKind.I64 or PrimitiveKind.F16 or PrimitiveKind.F32 or PrimitiveKind.F64
        or PrimitiveKind.Uuid;

    public static bool IsInteger(PrimitiveKind kind) => kind is not (PrimitiveKind.Bool or PrimitiveKind.F16
        or PrimitiveKind.F32 or PrimitiveKind.F64 or PrimitiveKind.Uuid);

    public static bool IsFloat(PrimitiveKind kind) => kind is PrimitiveKind.F16 or PrimitiveKind.F32 or PrimitiveKind.F64;

    public static bool IsSigned(PrimitiveKind kind) => kind is PrimitiveKind.I8 or PrimitiveKind.I16 or PrimitiveKind.I24
        or PrimitiveKind.I32 or PrimitiveKind.I40 or PrimitiveKind.I64 or PrimitiveKind.VarInt32 or PrimitiveKind.VarInt64
        or PrimitiveKind.ZigZag32 or PrimitiveKind.ZigZag64;

    public static bool IsVariable(PrimitiveKind kind) => kind is PrimitiveKind.VarUInt32 or PrimitiveKind.VarUInt64
        or PrimitiveKind.VarInt32 or PrimitiveKind.VarInt64 or PrimitiveKind.ZigZag32 or PrimitiveKind.ZigZag64;

    /// <summary>Number of value bits (not wire bytes).</summary>
    public static int Bits(PrimitiveKind kind) => kind switch
    {
        PrimitiveKind.Bool => 1,
        PrimitiveKind.U8 or PrimitiveKind.I8 => 8,
        PrimitiveKind.U16 or PrimitiveKind.I16 or PrimitiveKind.F16 => 16,
        PrimitiveKind.U24 or PrimitiveKind.I24 => 24,
        PrimitiveKind.U32 or PrimitiveKind.I32 or PrimitiveKind.F32 or PrimitiveKind.VarUInt32
            or PrimitiveKind.VarInt32 or PrimitiveKind.ZigZag32 => 32,
        PrimitiveKind.U40 or PrimitiveKind.I40 => 40,
        PrimitiveKind.U64 or PrimitiveKind.I64 or PrimitiveKind.F64 or PrimitiveKind.VarUInt64 or PrimitiveKind.VarInt64
            or PrimitiveKind.ZigZag64 => 64,
        PrimitiveKind.Uuid => 128,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown primitive kind"),
    };

    /// <summary>Fixed wire size, or the minimum size (1) for variable-length integers.</summary>
    public static int MinWireSize(PrimitiveKind kind) => kind switch
    {
        PrimitiveKind.Bool or PrimitiveKind.U8 or PrimitiveKind.I8 => 1,
        PrimitiveKind.U16 or PrimitiveKind.I16 or PrimitiveKind.F16 => 2,
        PrimitiveKind.U24 or PrimitiveKind.I24 => 3,
        PrimitiveKind.U32 or PrimitiveKind.I32 or PrimitiveKind.F32 => 4,
        PrimitiveKind.U40 or PrimitiveKind.I40 => 5,
        PrimitiveKind.U64 or PrimitiveKind.I64 or PrimitiveKind.F64 => 8,
        PrimitiveKind.Uuid => 16,
        PrimitiveKind.VarUInt32 or PrimitiveKind.VarUInt64 or PrimitiveKind.VarInt32 or PrimitiveKind.VarInt64
            or PrimitiveKind.ZigZag32 or PrimitiveKind.ZigZag64 => 1,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown primitive kind"),
    };

    /// <summary>The values a kind can hold. Floats and <c>uuid</c> have no integer range and report the full decimal range.</summary>
    public static (decimal Min, decimal Max) Range(PrimitiveKind kind) => kind switch
    {
        PrimitiveKind.Bool => (0, 1),
        PrimitiveKind.U8 => (byte.MinValue, byte.MaxValue),
        PrimitiveKind.I8 => (sbyte.MinValue, sbyte.MaxValue),
        PrimitiveKind.U16 => (ushort.MinValue, ushort.MaxValue),
        PrimitiveKind.I16 => (short.MinValue, short.MaxValue),
        PrimitiveKind.U24 => (0, 16777215),
        PrimitiveKind.I24 => (-8388608, 8388607),
        PrimitiveKind.U32 or PrimitiveKind.VarUInt32 => (uint.MinValue, uint.MaxValue),
        PrimitiveKind.I32 or PrimitiveKind.VarInt32 or PrimitiveKind.ZigZag32 => (int.MinValue, int.MaxValue),
        PrimitiveKind.U40 => (0, 1099511627775),
        PrimitiveKind.I40 => (-549755813888, 549755813887),
        PrimitiveKind.U64 or PrimitiveKind.VarUInt64 => (ulong.MinValue, ulong.MaxValue),
        PrimitiveKind.I64 or PrimitiveKind.VarInt64 or PrimitiveKind.ZigZag64 => (long.MinValue, long.MaxValue),
        PrimitiveKind.F16 or PrimitiveKind.F32 or PrimitiveKind.F64 or PrimitiveKind.Uuid => (decimal.MinValue, decimal.MaxValue),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown primitive kind"),
    };
}

/// <summary>A type expression as written in a field, an array element, a variant case, ...</summary>
public abstract record TypeRef
{
    public abstract override string ToString();
}

/// <summary>A primitive. <see cref="Endian"/> is null when the project default applies.</summary>
public sealed record PrimitiveRef(PrimitiveKind Kind, Endian? Endian = null) : TypeRef
{
    public override string ToString() => Primitives.Name(Kind) + Endian switch
    {
        Model.Endian.Little => "le",
        Model.Endian.Big => "be",
        _ => "",
    };
}

/// <summary>
/// A reference to a named definition. <see cref="As"/> overrides the wire encoding of an enum,
/// <see cref="Tag"/> supplies the tag expression of a variant with an external tag, <see cref="Args"/> are the
/// expressions for the <see cref="StructDef.Params"/> of a struct.
/// </summary>
public sealed record NamedRef(string Name, PrimitiveRef? As = null, string? Tag = null, IReadOnlyList<string>? Args = null) : TypeRef
{
    /// <summary>The parameter arguments as written; empty without.</summary>
    public IReadOnlyList<string> Arguments => Args ?? [];

    /// <summary>A plain reference: no encoding, tag or arguments.</summary>
    public bool IsPlain => As == null && Tag == null && Arguments.Count == 0;

    public bool Equals(NamedRef? other) =>
        other != null && Name == other.Name && As == other.As && Tag == other.Tag && Arguments.SequenceEqual(other.Arguments);

    public override int GetHashCode() => Arguments.Aggregate(HashCode.Combine(Name, As, Tag), HashCode.Combine);

    public override string ToString() => Arguments.Count > 0 ? $"{Name}({string.Join(", ", Arguments)})" : As == null && Tag == null ? Name : $"{Name}({As}{Tag})";
}

public enum LengthKind
{
    /// <summary>The project's default length prefix.</summary>
    Default,
    /// <summary>A length prefix of the given primitive type.</summary>
    Prefix,
    /// <summary>A constant number of elements or bytes.</summary>
    Fixed,
    /// <summary>An expression over earlier fields.</summary>
    Expression,
    /// <summary>Everything up to the end of the enclosing data.</summary>
    Eof,
    /// <summary>A zero terminator (strings and bytes only).</summary>
    Zero,
    /// <summary>
    /// Arrays only: elements follow until one for which <see cref="LengthSpec.Expression"/>, evaluated over that
    /// element's fields, is true. That element is the last one.
    /// </summary>
    Until,
    /// <summary>
    /// Arrays only: elements follow until the sum of their weights (<see cref="StructDef.Weight"/>, <see cref="VariantCase.Weight"/>,
    /// 1 for a bit) is the total, which <see cref="LengthSpec.Expression"/> gives: a number or an expression over earlier fields
    /// and parameters. The element that reaches the total is the last one.
    /// </summary>
    Total,
}

public sealed record LengthSpec(LengthKind Kind, PrimitiveRef? Prefix = null, int Fixed = 0, string? Expression = null)
{
    public static readonly LengthSpec Default = new(LengthKind.Default);
    public static readonly LengthSpec Eof = new(LengthKind.Eof);
    public static readonly LengthSpec Zero = new(LengthKind.Zero);

    public override string ToString() => Kind switch
    {
        LengthKind.Default => "default",
        LengthKind.Prefix => Prefix!.ToString(),
        LengthKind.Fixed => Fixed.ToString(System.Globalization.CultureInfo.InvariantCulture),
        LengthKind.Expression => Expression!,
        LengthKind.Eof => "eof",
        LengthKind.Until => "until " + Expression,
        LengthKind.Total => "total " + Expression,
        _ => "zero",
    };
}

public enum StringEncoding
{
    Utf8,
    /// <summary>Java's modified UTF-8 (NBT strings, DataInput).</summary>
    Mutf8,
    Ascii,
    Latin1,
    Utf16Le,
    Utf16Be,
}

/// <summary>How a string fills a field of a fixed number of bytes (a fixed or expression length).</summary>
public enum StringPadding
{
    /// <summary>The string takes exactly the length.</summary>
    None,
    /// <summary>The string is followed by pad characters up to the length; trailing pad characters are dropped when read.</summary>
    Padded,
    /// <summary>
    /// The string ends at the first NUL, or at the length when there is none; the rest of the field is skipped when read
    /// and written as NULs.
    /// </summary>
    Terminated,
}

/// <summary>What happens to padding that isn't what a writer would produce, so that the data wouldn't re-encode the same.</summary>
public enum PaddingCheck
{
    /// <summary>Accepted silently.</summary>
    Ignore,
    /// <summary>Accepted with a warning (in the simulator; generated code accepts it silently).</summary>
    Warn,
    /// <summary>An error when decoding or encoding, in the simulator and in generated code.</summary>
    Strict,
}

/// <summary>
/// A string whose length is counted in bytes. <see cref="Pad"/> is the pad character of <see cref="StringPadding.Padded"/>
/// strings (NUL for <see cref="StringPadding.Terminated"/>). <see cref="Check"/> is null when the project default applies.
/// <see cref="Max"/> is the most characters (UTF-16 code units) the string may have, checked when reading and writing.
/// </summary>
public sealed record StringRef(StringEncoding? Encoding, LengthSpec Length, StringPadding Padding = StringPadding.None, char Pad = '\0',
    PaddingCheck? Check = null, int? Max = null) : TypeRef
{
    public override string ToString() => $"string({Encoding?.ToString() ?? "default"}, {Length}" +
                                         (Padding == StringPadding.None ? "" : $", pad {Dsl.TypeExpressions.FormatPad(Padding, Pad)}") +
                                         (Check is { } check ? $", check {Dsl.TypeExpressions.CheckName(check)}" : "") +
                                         (Max is { } max ? $", max {max})" : ")");
}

public sealed record BytesRef(LengthSpec Length) : TypeRef
{
    public override string ToString() => $"bytes({Length})";
}

public sealed record ArrayRef(TypeRef Element, LengthSpec Length) : TypeRef
{
    public override string ToString() => $"{Element}[{Length}]";
}

public sealed record MapRef(TypeRef Key, TypeRef Value, LengthSpec Length) : TypeRef
{
    public override string ToString() => $"map<{Key}, {Value}>[{Length}]";
}

/// <summary>A value preceded by a boolean presence byte.</summary>
public sealed record OptionalRef(TypeRef Inner) : TypeRef
{
    public override string ToString() => $"{Inner}?";
}

/// <summary>
/// A value stored in a byte window of the given length (length-delimited sub-structure). With <see cref="Fill"/> (a
/// fixed or expression length only), the value may be shorter: the rest of the window repeats the fill pattern, lowercase
/// hex such as <c>00</c> or <c>dead</c>. <see cref="Check"/> is null when the project default applies.
/// </summary>
public sealed record SizedRef(TypeRef Inner, LengthSpec Length, string? Fill = null, PaddingCheck? Check = null) : TypeRef
{
    public override string ToString() => $"sized({Inner}, {Length}" + (Fill != null ? $", fill {Dsl.TypeExpressions.FormatFill(Fill)}" : "") +
                                         (Check is { } check ? $", check {Dsl.TypeExpressions.CheckName(check)})" : ")");
}

/// <summary>
/// Padding up to the next multiple of <see cref="To"/> bytes, counted from the start of the struct, or from the start of
/// the field <see cref="From"/> of the same struct. It has no value: no JSON entry and no generated member, so it is only
/// valid as the direct type of a struct field. <see cref="Fill"/> is the pad pattern like that of <see cref="SizedRef"/>
/// (lowercase hex, null for zero bytes), <see cref="Check"/> is null when the project default applies. <see cref="Max"/> is
/// the most bytes the content before the padding may take.
/// </summary>
public sealed record AlignRef(int To, string? From = null, string? Fill = null, PaddingCheck? Check = null, int? Max = null) : TypeRef
{
    public override string ToString() => $"align({To}" + (From != null ? $", from {From}" : "") +
                                         (Fill != null ? $", fill {Dsl.TypeExpressions.FormatFill(Fill)}" : "") +
                                         (Check is { } check ? $", check {Dsl.TypeExpressions.CheckName(check)}" : "") +
                                         (Max is { } max ? $", max {max})" : ")");
}

/// <summary>One bit, a boolean in JSON. Only valid inside a <see cref="BitRegionRef"/>. The short form is the reserved name <c>bit</c>.</summary>
public sealed record BitRef : TypeRef
{
    public override string ToString() => "bit";
}

/// <summary>
/// An integer of <see cref="WidthExpr"/> bits, most significant bit first: unsigned (<c>{uint: n}</c>), two's complement
/// (<see cref="Signed"/>, <c>{int: n}</c>), or biased (<c>{uint: n, excess: k}</c>: the bits hold the value plus <see cref="Excess"/>).
/// The width is an integer literal (kept as its decimal text) or an expression over parameters and earlier fields. Only valid
/// inside a <see cref="BitRegionRef"/> (or as the tag of a variant in one).
/// </summary>
public sealed record BitIntRef(string WidthExpr, bool Signed = false, long Excess = 0) : TypeRef
{
    /// <summary>The width when it is an integer literal, else null.</summary>
    public long? LiteralWidth => long.TryParse(WidthExpr, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var width)
        ? width
        : null;

    public override string ToString() => $"{(Signed ? "int" : "uint")}({WidthExpr}" + (Excess != 0 ? $", excess {Excess})" : ")");
}

/// <summary>
/// A variable-length unsigned integer in groups of <c>[continue bit][Group data bits]</c>, least significant group first.
/// <see cref="Max"/> is the most bits the value may have. Only valid inside a <see cref="BitRegionRef"/>.
/// </summary>
public sealed record BitVarRef(int Group, int Max = BitVarRef.DefaultMax) : TypeRef
{
    public const int DefaultMax = 32;

    public override string ToString() => $"bitvar({Group}" + (Max != DefaultMax ? $", max {Max})" : ")");
}

/// <summary>
/// A bit-domain type (<see cref="BitRef"/>, <see cref="BitIntRef"/>, <see cref="BitVarRef"/>, structs and variants made of them,
/// arrays of them) read and written most significant bit first, starting at the current byte and ending byte aligned. The bits
/// left in the last byte are padded with the leading bits of <see cref="Fill"/>; with <see cref="Always"/> a whole byte of padding
/// follows an aligned end. <see cref="Check"/> (null: the project default) is what happens to padding that isn't the pattern.
/// The JSON value is the inner type's.
/// </summary>
public sealed record BitRegionRef(TypeRef Inner, byte Fill = 0, bool Always = false, PaddingCheck? Check = null) : TypeRef
{
    public override string ToString() => $"bits({Inner}" + (Fill != 0 ? $", fill 0x{Fill:x2}" : "") + (Always ? ", always" : "") +
                                         (Check is { } check ? $", check {Dsl.TypeExpressions.CheckName(check)})" : ")");
}

/// <summary>A fractional number stored as a scaled integer: value = raw / 2^FractionBits.</summary>
public sealed record FixedPointRef(PrimitiveRef Base, int FractionBits) : TypeRef
{
    public override string ToString() => $"fixed({Base}, {FractionBits})";
}

/// <summary>
/// A value of a native type (<c>nbt</c>, ...), one the DSL can't describe: code reads and writes it. <see cref="Args"/>
/// are the arguments as written; those left out come from the project's defaults (see <c>NativeTypes.Bind</c>).
/// </summary>
public sealed record NativeRef(string Name, IReadOnlyList<string> Args) : TypeRef
{
    public NativeRef(string name) : this(name, [])
    {
    }

    private readonly IReadOnlyList<string> _args = Args;

    public IReadOnlyList<string> Args
    {
        get => _args;
        init
        {
            _args = value;
            Types = [];
        }
    }

    /// <summary>
    /// The type arguments parsed: per argument, its type when it is given for a type parameter, else null. Filled in by
    /// the project (<c>FormatProject.Normalize</c>), which knows the parameters; empty until then, and when
    /// <see cref="Args"/> change. Not part of equality: it follows from the arguments.
    /// </summary>
    public IReadOnlyList<TypeRef?> Types { get; init; } = [];

    public bool Equals(NativeRef? other) => other != null && Name == other.Name && Args.SequenceEqual(other.Args);

    public override int GetHashCode() => Args.Aggregate(Name.GetHashCode(), HashCode.Combine);

    public override string ToString() => Args.Count == 0 ? Name : $"{Name}({string.Join(", ", Args)})";
}
