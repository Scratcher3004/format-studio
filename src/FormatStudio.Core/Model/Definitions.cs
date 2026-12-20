using System.Text.Json.Nodes;
using FormatStudio.Projects;

namespace FormatStudio.Model;

public sealed record SourceLocation(string File, int Line = 0, int Column = 0)
{
    public override string ToString() => Line > 0 ? $"{File}:{Line}:{Column}" : File;
}

/// <summary>How an integer is written in the DSL (<c>39</c>, <c>0x27</c>, <c>0b100111</c>). The editor shows it the same way.</summary>
public enum NumberBase
{
    Decimal,
    Hex,
    Binary,
}

/// <summary>A named definition: one DSL file.</summary>
public abstract class TypeDef
{
    public required string Name { get; set; }
    /// <summary>Human-readable name, e.g. the original name from an imported schema.</summary>
    public string? Title { get; set; }
    public string? Doc { get; set; }
    public SourceLocation? Source { get; set; }

    /// <summary>The library the definition comes from, or null for a definition of the project itself.</summary>
    public FormatModule? Owner { get; set; }

    /// <summary>A name that refers to this definition in every project that loads it: <c>Library.Name</c> for a library's.</summary>
    public string QualifiedName => Owner == null ? Name : $"{Owner.Name}.{Name}";

    /// <summary>Code generation skips this definition (e.g. it is written by hand); null when every target generates it.</summary>
    public CodegenSkip? SkipCodegen { get; set; }

    /// <summary>The DSL keyword: struct, packet, enum, variant, alias, bitfield.</summary>
    public abstract string Kind { get; }
}

/// <summary>
/// Which codegen targets skip a definition: all of them, or those whose name or generator is listed. Skipped types are
/// still referenced by the generated code, so their code must come from elsewhere.
/// </summary>
public sealed record CodegenSkip(bool All, IReadOnlyList<string> Targets)
{
    public static CodegenSkip Everywhere { get; } = new(true, []);

    /// <param name="target">The target's name.</param>
    /// <param name="generator">The target's generator, e.g. <c>java-stream</c>.</param>
    public bool Skips(string target, string generator) => All || Targets.Contains(target) || Targets.Contains(generator);

    public bool Equals(CodegenSkip? other) => other != null && All == other.All && Targets.SequenceEqual(other.Targets);

    public override int GetHashCode() => HashCode.Combine(All, Targets.Count);
}

public sealed class FieldDef
{
    public required string Name { get; set; }
    public string? Title { get; set; }
    public string? Doc { get; set; }
    public required TypeRef Type { get; set; }

    /// <summary>The field is only present when this expression is true (no presence byte).</summary>
    public string? If { get; set; }

    /// <summary>The field always has this value. It is written as is and checked when read.</summary>
    public JsonNode? Const { get; set; }
    public NumberBase ConstBase { get; set; }

    /// <summary>The value is calculated from this expression when encoding (e.g. <c>len(items)</c>).</summary>
    public string? Computed { get; set; }

    /// <summary>
    /// With <see cref="Computed"/>: when decoding, the expression is evaluated again from the decoded values and compared with the
    /// value read. <see cref="PaddingCheck.Warn"/> adds a warning (the simulator only, generated code does nothing),
    /// <see cref="PaddingCheck.Strict"/> is an error (also in generated code). <see cref="PaddingCheck.Ignore"/> is not valid; null is no check.
    /// </summary>
    public PaddingCheck? Verify { get; set; }

    /// <summary>
    /// With <see cref="Computed"/>: the field is not on the wire and not in the JSON value; it only holds the calculated value
    /// (always evaluated, also when decoding), so that expressions of later fields and weights can read it instead of repeating
    /// the expression. Its <see cref="Type"/> is the type of that value. Code that walks the fields of the wire must skip it.
    /// </summary>
    public bool Virtual { get; set; }

    public JsonNode? Default { get; set; }
    public NumberBase DefaultBase { get; set; }
    public decimal? Min { get; set; }
    public NumberBase MinBase { get; set; }
    public decimal? Max { get; set; }
    public NumberBase MaxBase { get; set; }
    public int? MinLength { get; set; }
    public int? MaxLength { get; set; }
    public int? MinItems { get; set; }
    public int? MaxItems { get; set; }
    public string? Pattern { get; set; }

    public SourceLocation? Source { get; set; }

    /// <summary>
    /// The field has a value: it is not an <see cref="AlignRef"/>, which only pads and has no JSON entry and no member in
    /// generated code.
    /// </summary>
    public bool HasValue => Type is not AlignRef;

    /// <summary>The field is part of the value the user supplies (not const, not computed and not padding).</summary>
    public bool IsInput => HasValue && Const == null && Computed == null;
}

/// <summary>A parameter of a struct: a name and the type of the value passed.</summary>
public sealed class ParamDef
{
    public required string Name { get; set; }
    public required TypeRef Type { get; set; }
    public string? Doc { get; set; }
}

/// <summary>A sequence of fields. Packets are structs with an id.</summary>
public sealed class StructDef : TypeDef
{
    public List<FieldDef> Fields { get; } = [];

    /// <summary>
    /// Values the use site passes in (<c>Section(palette.size, compressed)</c>): they are not on the wire, and the
    /// struct's expressions can use them like fields. Booleans, integers and enums.
    /// </summary>
    public List<ParamDef> Params { get; } = [];

    /// <summary>
    /// What an element of an array with a <see cref="LengthKind.Total"/> length counts for: an expression over the struct's own
    /// fields (not its parameters), a non-negative integer. Null when the struct isn't such an element.
    /// </summary>
    public string? Weight { get; set; }
    public bool IsPacket { get; set; }
    public long? Id { get; set; }
    public NumberBase IdBase { get; set; } = NumberBase.Hex;
    /// <summary>A packet's id as text instead of a number (<see cref="Id"/>), e.g. a channel name such as <c>mod:move</c>.</summary>
    public string? TextId { get; set; }

    /// <summary>Whether the packet has an id, a number or text.</summary>
    public bool HasId => Id != null || TextId != null;

    /// <summary>The id for messages and the UI: the number in decimal, or the text; null without an id.</summary>
    public string? IdText => TextId ?? Id?.ToString(System.Globalization.CultureInfo.InvariantCulture);
    /// <summary>Free-form packet groups, e.g. a direction or a protocol state.</summary>
    public List<string> Groups { get; } = [];

    public override string Kind => IsPacket ? "packet" : "struct";
}

public sealed class EnumMember
{
    public required string Name { get; set; }
    public long Value { get; set; }
    public NumberBase Base { get; set; }
    public string? Title { get; set; }
    public string? Doc { get; set; }
}

public sealed class EnumDef : TypeDef
{
    /// <summary>The default wire type. Use sites may override it with <c>as</c>.</summary>
    public PrimitiveRef Type { get; set; } = new(PrimitiveKind.VarUInt32);
    public List<EnumMember> Members { get; } = [];
    public bool Flags { get; set; }
    /// <summary>Values that are not members are kept instead of reported as errors.</summary>
    public bool AllowUnknown { get; set; }

    public override string Kind => "enum";

    public EnumMember? FindByName(string name) => Members.FirstOrDefault(m => m.Name == name);
    public EnumMember? FindByValue(long value) => Members.FirstOrDefault(m => m.Value == value);
}

public sealed class VariantCase
{
    public required string Name { get; set; }
    /// <summary>Numeric tag, or null when <see cref="TagMember"/> gives the tag.</summary>
    public long? TagValue { get; set; }
    public NumberBase TagBase { get; set; }
    /// <summary>The enum member name of the tag, or the tag itself when the tags are strings.</summary>
    public string? TagMember { get; set; }
    /// <summary>The payload, or null for a case without data.</summary>
    public TypeRef? Type { get; set; }

    /// <summary>
    /// What an element of this case counts for in an array with a <see cref="LengthKind.Total"/> length: an expression over the
    /// fields of the payload struct, or over <c>value</c> for another payload; a constant for a case without payload.
    /// </summary>
    public string? Weight { get; set; }
    public string? Title { get; set; }
    public string? Doc { get; set; }
}

public enum VariantTagKind
{
    /// <summary>Numbers.</summary>
    Integer,
    /// <summary>Members of the enum named by <see cref="VariantDef.Tag"/>.</summary>
    Enum,
    /// <summary>Strings, e.g. registry names.</summary>
    String,
}

/// <summary>
/// A tagged union. The tag is read before the case when <see cref="Tag"/> is set, otherwise the use site supplies it
/// as an expression (<c>{type: X, tag: "kind"}</c>).
/// </summary>
public sealed class VariantDef : TypeDef
{
    /// <summary>
    /// A primitive, a string type, a reference to an enum, or an unsigned <see cref="BitIntRef"/> of a constant width (the variant is
    /// then made of bits). Null when the tag is always external.
    /// </summary>
    public TypeRef? Tag { get; set; }
    public List<VariantCase> Cases { get; } = [];

    public override string Kind => "variant";
}

/// <summary>Another name for a type expression.</summary>
public sealed class AliasDef : TypeDef
{
    public required TypeRef Target { get; set; }
    public override string Kind => "alias";
}

public sealed class BitFieldMember
{
    public required string Name { get; set; }
    public int Bits { get; set; }
    public bool Signed { get; set; }
    /// <summary>Optional interpretation: <c>bool</c> or an enum name.</summary>
    public string? Type { get; set; }
    public string? Title { get; set; }
    public string? Doc { get; set; }
}

/// <summary>An integer split into bit ranges, first member in the most significant bits.</summary>
public sealed class BitfieldDef : TypeDef
{
    public PrimitiveRef Base { get; set; } = new(PrimitiveKind.U8);
    public List<BitFieldMember> Members { get; } = [];
    /// <summary>When true the first member occupies the least significant bits.</summary>
    public bool LsbFirst { get; set; }

    public override string Kind => "bitfield";
}
