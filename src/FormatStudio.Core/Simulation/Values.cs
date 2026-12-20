using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using FormatStudio.Expressions;
using FormatStudio.Model;
using FormatStudio.Projects;

namespace FormatStudio.Simulation;

/// <summary>A decoded region of the input: one value with its byte range.</summary>
public sealed class SpanNode
{
    public required string Name { get; init; }
    public required string Path { get; init; }
    /// <summary>The type as written, e.g. <c>varuint32</c> or <c>ActorLink[]</c>.</summary>
    public required string Type { get; init; }
    public int Offset { get; set; }
    /// <summary>The bytes the value covers: with <see cref="BitOffset"/>, the bytes of its bits, partial ones included.</summary>
    public int Length { get; set; }

    /// <summary>The bit the value starts at, counted from the start of the data; set for values inside a bit region, null for those of whole bytes.</summary>
    public long? BitOffset { get; set; }

    /// <summary>The number of bits the value takes; set together with <see cref="BitOffset"/>.</summary>
    public int? BitLength { get; set; }

    /// <summary>A short display of the value for leaves.</summary>
    public string? Display { get; set; }
    public string? Error { get; set; }
    public List<SpanNode> Children { get; } = [];

    public IEnumerable<SpanNode> Descendants() => Children.SelectMany(c => c.Descendants().Prepend(c));

    /// <summary>The bits the node covers: its own bits inside a bit region, else all the bits of its bytes.</summary>
    public (long Start, long End) BitRange => BitOffset is { } start ? (start, start + (BitLength ?? 0)) : ((long)Offset * 8, ((long)Offset + Length) * 8);

    /// <summary>The deepest node containing the bit at <paramref name="bit"/> (counted from the start of the data).</summary>
    public SpanNode? AtBit(long bit)
    {
        var (start, end) = BitRange;
        if (bit < start || bit >= end) return null;
        foreach (var child in Children)
            if (child.AtBit(bit) is { } hit) return hit;
        return this;
    }

    /// <summary>The deepest node containing the byte at <paramref name="offset"/>.</summary>
    public SpanNode? At(int offset)
    {
        if (offset < Offset || offset >= Offset + Length) return null;
        foreach (var child in Children)
            if (child.At(offset) is { } hit) return hit;
        return this;
    }
}

/// <summary>Helpers for the JSON representation of values.</summary>
public static class JsonValues
{
    public static decimal? Number(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        switch (value.GetValueKind())
        {
            case JsonValueKind.Number:
                return decimal.TryParse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;
            case JsonValueKind.True:
                return 1;
            case JsonValueKind.False:
                return 0;
            case JsonValueKind.String:
                var text = value.GetValue<string>();
                if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                    && ulong.TryParse(text[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex)) return hex;
                return decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
            default:
                return null;
        }
    }

    public static double? Double(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        if (value.GetValueKind() == JsonValueKind.Number) return double.Parse(value.ToJsonString(), CultureInfo.InvariantCulture);
        if (value.GetValueKind() == JsonValueKind.String)
        {
            return value.GetValue<string>() switch
            {
                "NaN" => double.NaN,
                "Infinity" => double.PositiveInfinity,
                "-Infinity" => double.NegativeInfinity,
                var text => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null,
            };
        }

        return null;
    }

    public static string? String(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

    public static JsonNode FromDouble(double value) => double.IsFinite(value)
        ? JsonValue.Create(value)
        : JsonValue.Create(double.IsNaN(value) ? "NaN" : value > 0 ? "Infinity" : "-Infinity");

    public static JsonNode FromInteger(decimal value) => value >= long.MinValue && value <= long.MaxValue
        ? JsonValue.Create((long)value)
        : JsonValue.Create((ulong)value);

    public static bool DeepEquals(JsonNode? a, JsonNode? b)
    {
        if (Number(a) is { } x && Number(b) is { } y && a!.GetValueKind() != JsonValueKind.String && b!.GetValueKind() != JsonValueKind.String)
            return x == y;
        return JsonNode.DeepEquals(a, b);
    }

    private static readonly JsonSerializerOptions Indented = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string ToText(JsonNode? node, bool indented = true) => node?.ToJsonString(indented ? Indented : null) ?? "null";
}

/// <summary>Fields of a struct value for expression evaluation.</summary>
internal sealed class StructScope : IExprScope, IEncodedBytesScope
{
    private readonly ValueContext _context;
    private readonly HashSet<string> _computing = [];

    public StructScope(ValueContext context, StructDef definition, JsonObject value, StructScope? parent,
        IReadOnlyDictionary<string, object?>? arguments = null)
    {
        _context = context;
        Definition = definition;
        Value = value;
        Parent = parent;
        Arguments = arguments;
    }

    /// <summary>The values of the struct's parameters; null for a struct without.</summary>
    public IReadOnlyDictionary<string, object?>? Arguments { get; }

    public StructDef Definition { get; }
    public JsonObject Value { get; }
    public StructScope? Parent { get; }
    public StructScope Root => Parent?.Root ?? this;

    public bool TryGet(string name, out object? value)
    {
        value = null;
        switch (name)
        {
            case "_parent":
                value = Parent;
                return Parent != null;
            case "_root":
                value = Root;
                return true;
        }

        if (Arguments != null && Arguments.TryGetValue(name, out value)) return true;

        var field = Definition.Fields.FirstOrDefault(f => f.Name == name);
        if (field == null) return false;

        // A virtual field isn't in the value, so it is calculated whenever it is read, also when decoding.
        if (field.Computed != null && (_context.EvaluateComputed || field.Virtual))
        {
            value = EvaluateComputed(field);
            return true;
        }

        var node = Value[name] ?? field.Const;
        value = _context.ToExprValue(node, field.Type, this);
        return true;
    }

    /// <summary>Evaluates the expression of a computed field; a field that needs itself is an error (see <see cref="Part"/>).</summary>
    public object? EvaluateComputed(FieldDef field)
    {
        if (!_computing.Add(field.Name)) throw new ExprException($"'{field.Name}' depends on itself");
        try
        {
            return _context.Evaluator.Evaluate(Expr.Parse(field.Computed!), this);
        }
        finally
        {
            _computing.Remove(field.Name);
        }
    }

    public long EncodedSize(IReadOnlyList<string> fields) => fields.Sum(name => Part(name, "sizeof", sizeOnly: true).Size);

    public byte[] EncodedBytes(IReadOnlyList<string> fields) =>
        fields.SelectMany(name => Part(name, "crc32", sizeOnly: false).Bytes ?? []).ToArray();

    /// <summary>
    /// The bytes of one field for <c>sizeof</c> and <c>crc32</c>: nothing when its condition is false, the encoded const or
    /// computed or given value otherwise. The field that is being calculated has no bytes yet: <c>sizeof</c> counts its fixed
    /// size, <c>crc32</c> can't include it.
    /// </summary>
    private (byte[]? Bytes, long Size) Part(string name, string function, bool sizeOnly)
    {
        var field = Definition.Fields.FirstOrDefault(f => f.Name == name) ?? throw new ExprException($"{function}() names '{name}', which is not a field of {Definition.Name}");
        if (!field.HasValue) throw new ExprException($"{function}() names '{name}', which is an align field and has no value");
        if (_computing.Contains(name))
        {
            if (!sizeOnly) throw new ExprException($"{function}() can't include '{name}', the field it is calculated for");
            return (null, _context.Project.FixedWireSize(field.Type)
                ?? throw new ExprException($"sizeof() includes '{name}', the field it is calculated for, which has no fixed size"));
        }

        if (field.If != null && !_context.Evaluator.EvaluateBool(Expr.Parse(field.If), this)) return (null, 0);
        var value = field.Const
            ?? (field.Computed != null && _context.EvaluateComputed ? _context.FromExprValue(EvaluateComputed(field), field.Type) : Value[name] ?? field.Default);
        if (value == null && !_context.IsNullable(field.Type)) throw new ExprException($"Missing field '{name}'");
        var bytes = _context.EncodeValue?.Invoke(field.Type, value, this, name) ?? throw new ExprException($"{function}() can't be used here");
        return (bytes, bytes.Length);
    }
}

/// <summary>Members of a bitfield, or any other name-to-value mapping, for expression evaluation.</summary>
internal sealed class DictionaryScope(Dictionary<string, object?> values) : IExprScope
{
    public bool TryGet(string name, out object? value) => values.TryGetValue(name, out value);
}

/// <summary>Converts JSON values into expression values.</summary>
internal sealed class ValueContext
{
    public ValueContext(FormatProject project, bool evaluateComputed)
    {
        Project = project;
        EvaluateComputed = evaluateComputed;
        Evaluator = new ExprEvaluator((enumName, member) =>
            Project.Find(enumName) is EnumDef e && e.FindByName(member) is { } m ? m.Value : null);
    }

    public FormatProject Project { get; }
    /// <summary>When encoding, computed fields are calculated from the other fields instead of read from the value.</summary>
    public bool EvaluateComputed { get; }
    public ExprEvaluator Evaluator { get; }

    /// <summary>
    /// Encodes a value of a type into new bytes, with the diagnostics of the encoding dropped; set by the codec for
    /// <c>sizeof</c> and <c>crc32</c>. The scope is the struct whose fields the value may depend on.
    /// </summary>
    public Func<TypeRef, JsonNode?, StructScope, string, byte[]>? EncodeValue { get; set; }

    /// <summary>Whether a value of the type may be left out (null): optional values and natives that allow it.</summary>
    public bool IsNullable(TypeRef type) => Project.Unalias(type) switch
    {
        OptionalRef => true,
        NativeRef native => Project.Bind(native).Type.Nullable,
        _ => false,
    };

    /// <summary>The JSON value of a computed field's expression value, as the field's type.</summary>
    public JsonNode? FromExprValue(object? value, TypeRef type) => value switch
    {
        null => null,
        bool b => Project.Unalias(type) is PrimitiveRef { Kind: PrimitiveKind.Bool } ? JsonValue.Create(b) : JsonValue.Create(b ? 1 : 0),
        decimal d => Project.Unalias(type) is PrimitiveRef { Kind: PrimitiveKind.Bool } ? JsonValue.Create(d != 0) : JsonValues.FromInteger(d),
        double d => JsonValues.FromDouble(d),
        string s => JsonValue.Create(s),
        byte[] bytes => JsonValue.Create(Hex.Format(bytes)),
        _ => throw new ExprException($"A computed value of type {value.GetType().Name} can't be written"),
    };

    /// <summary>
    /// The values for the parameters of <paramref name="structDef"/>: the arguments of the reference evaluated in the scope
    /// of the struct holding it (an empty scope at the top, where only constants work). Null for a struct without parameters.
    /// </summary>
    public IReadOnlyDictionary<string, object?>? Arguments(NamedRef named, StructDef structDef, StructScope? scope)
    {
        if (structDef.Params.Count == 0)
        {
            if (named.Arguments.Count > 0) throw new ExprException($"{structDef.Name} has no parameters");
            return null;
        }

        if (named.Arguments.Count != structDef.Params.Count)
        {
            throw new ExprException($"{structDef.Name} takes {structDef.Params.Count} argument(s) ({string.Join(", ", structDef.Params.Select(p => p.Name))}), "
                                   + (named.Arguments.Count == 0 ? "none given" : $"{named.Arguments.Count} given"));
        }

        IExprScope where = scope ?? (IExprScope)new DictionaryScope([]);
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        for (var i = 0; i < structDef.Params.Count; i++)
        {
            var parameter = structDef.Params[i];
            var value = Evaluator.Evaluate(Expr.Parse(named.Arguments[i]), where);
            if (Project.Unalias(parameter.Type) is PrimitiveRef primitive && value is decimal number)
            {
                if (primitive.Kind == PrimitiveKind.Bool) value = number != 0;
                else if (Primitives.Range(primitive.Kind) is var (min, max) && (number < min || number > max))
                    throw new ExprException($"The argument {named.Arguments[i]} of {structDef.Name}.{parameter.Name} is {number}, which doesn't fit {primitive}");
            }

            result[parameter.Name] = value;
        }

        return result;
    }

    public object? ToExprValue(JsonNode? node, TypeRef type, StructScope? parent)
    {
        if (node == null) return null;
        type = Project.Unalias(type);
        switch (type)
        {
            case PrimitiveRef { Kind: PrimitiveKind.Bool }:
                return node.GetValueKind() == JsonValueKind.True || JsonValues.Number(node) is { } n && n != 0;
            case PrimitiveRef { Kind: PrimitiveKind.F16 or PrimitiveKind.F32 or PrimitiveKind.F64 }:
            case FixedPointRef:
                return JsonValues.Double(node);
            case PrimitiveRef { Kind: PrimitiveKind.Uuid }:
                return JsonValues.String(node);
            case PrimitiveRef:
                return JsonValues.Number(node);
            case StringRef:
                return JsonValues.String(node);
            case BytesRef:
                return JsonValues.String(node) is { } hex ? Hex.Parse(hex) : null;
            case NativeRef native:
            {
                var bound = Project.Bind(native);
                return bound.Type.ExpressionValue(node, bound.Args);
            }
            case OptionalRef optional:
                return ToExprValue(node, optional.Inner, parent);
            case SizedRef sized:
                return ToExprValue(node, sized.Inner, parent);
            case BitRegionRef region:
                return ToExprValue(node, region.Inner, parent);
            case BitRef:
                return node.GetValueKind() == JsonValueKind.True || JsonValues.Number(node) is { } bit && bit != 0;
            case BitIntRef or BitVarRef:
                return JsonValues.Number(node);
            case ArrayRef array:
                return node is JsonArray items ? items.Select(item => ToExprValue(item, array.Element, parent)).ToList() : null;
            case MapRef:
                return node is JsonObject mapObject ? mapObject.Select(pair => (object?)pair.Key).ToList() : (node as JsonArray)?.Cast<object?>().ToList();
            case NamedRef named:
                switch (Project.Find(named.Name))
                {
                    case EnumDef enumDef:
                        return EnumValue(enumDef, node);
                    case StructDef structDef when node is JsonObject obj:
                        return new StructScope(this, structDef, obj, parent);
                    case VariantDef variant when node is JsonObject obj && obj.Count == 1:
                        var (caseName, caseValue) = obj.First();
                        var variantCase = variant.Cases.FirstOrDefault(c => c.Name == caseName);
                        if (variantCase == null) return null;
                        return new VariantValue(ExprTag(variant, variantCase), caseName,
                            variantCase.Type != null ? ToExprValue(caseValue, variantCase.Type, parent) : null);
                    case VariantDef variant when JsonValues.String(node) is { } caseOnly:
                        var bare = variant.Cases.FirstOrDefault(c => c.Name == caseOnly);
                        return bare == null ? null : new VariantValue(ExprTag(variant, bare), caseOnly, null);
                    case BitfieldDef bitfield when node is JsonObject obj:
                        return new DictionaryScope(bitfield.Members.ToDictionary(m => m.Name, m => m.Type switch
                        {
                            null => (object?)JsonValues.Number(obj[m.Name]),
                            "bool" => ToExprValue(obj[m.Name], new PrimitiveRef(PrimitiveKind.Bool), parent),
                            var enumName => ToExprValue(obj[m.Name], new NamedRef(enumName), parent),
                        }));
                }

                return null;
            default:
                return null;
        }
    }

    public decimal? EnumValue(EnumDef enumDef, JsonNode? node)
    {
        if (JsonValues.String(node) is { } text)
        {
            if (enumDef.FindByName(text) is { } member) return member.Value;
            if (enumDef.Flags && text.Contains('|'))
            {
                long flags = 0;
                foreach (var part in text.Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                {
                    if (enumDef.FindByName(part) is { } flag) flags |= flag.Value;
                    else if (JsonValues.Number(JsonValue.Create(part)) is { } number) flags |= (long)number;
                    else return null;
                }

                return flags;
            }
        }

        return JsonValues.Number(node);
    }

    /// <summary>The tag of a case: a long, or a string for string tags. Null when it can't be resolved.</summary>
    public object? CaseTag(VariantDef variant, VariantCase variantCase)
    {
        switch (Project.TagKind(variant))
        {
            case VariantTagKind.String:
                return variantCase.TagMember;
            case VariantTagKind.Enum when variantCase.TagMember != null:
                return Project.Find(((NamedRef)variant.Tag!).Name) is EnumDef enumDef && enumDef.FindByName(variantCase.TagMember) is { } member
                    ? member.Value
                    : null;
            default:
                return variantCase.TagValue;
        }
    }

    /// <summary>The tag as an expression value: a decimal or a string.</summary>
    private object ExprTag(VariantDef variant, VariantCase variantCase) => CaseTag(variant, variantCase) switch
    {
        long number => (decimal)number,
        { } text => text,
        null => 0m,
    };

    /// <summary>The case with the given tag (a number or a string, as read or evaluated).</summary>
    public VariantCase? FindCase(VariantDef variant, object? tag)
    {
        var key = NormalizeTag(tag);
        return key == null ? null : variant.Cases.FirstOrDefault(c => Equals(CaseTag(variant, c), key));
    }

    /// <summary>
    /// What an element of a <see cref="LengthKind.Total"/> array counts for: 1 for a bit, the weight of a struct over its fields,
    /// or that of the case of a variant (over the payload's fields, or <c>value</c>). Virtual fields are calculated for it, so
    /// the weight can use them. A negative or fractional weight is an error, as is an element without a weight.
    /// </summary>
    public long Weight(TypeRef element, JsonNode? item, StructScope? scope)
    {
        var type = Project.Unalias(element);
        switch (type)
        {
            case BitRef or BitIntRef or BitVarRef:
                return 1;
            case NamedRef named when Project.Find(named.Name) is StructDef structDef:
            {
                if (structDef.Weight == null) throw new ExprException($"Element type {structDef.Name} has no weight; add 'weight:' to it");
                var obj = item as JsonObject ?? throw new ExprException($"Expected an object for {structDef.Name}, got {Codec.Show(item)}");
                var itemScope = new StructScope(this, structDef, obj, scope, Arguments(named, structDef, scope));
                return AsWeight(Evaluator.Evaluate(Expr.Parse(structDef.Weight), itemScope), structDef.Name);
            }
            case NamedRef named when Project.Find(named.Name) is VariantDef variant:
            {
                var (caseName, payload) = item switch
                {
                    JsonObject { Count: 1 } obj => (obj.First().Key, obj.First().Value),
                    JsonValue when JsonValues.String(item) is { } bare => (bare, null),
                    _ => throw new ExprException($"Expected {{CaseName: value}} for {variant.Name}, got {Codec.Show(item)}"),
                };
                var variantCase = variant.Cases.FirstOrDefault(c => c.Name == caseName)
                                  ?? throw new ExprException($"{variant.Name} has no case '{caseName}'");
                if (variantCase.Weight == null) throw new ExprException($"Case {variantCase.Name} of {variant.Name} has no weight; add 'weight:' to it");
                IExprScope weightScope;
                if (variantCase.Type == null)
                    weightScope = new DictionaryScope([]);
                else if (Project.Unalias(variantCase.Type) is NamedRef payloadRef && Project.Find(payloadRef.Name) is StructDef payloadStruct)
                    weightScope = new StructScope(this, payloadStruct, payload as JsonObject ?? throw new ExprException($"Expected an object for {payloadStruct.Name}, got {Codec.Show(payload)}"),
                        scope, Arguments(payloadRef, payloadStruct, scope));
                else
                    weightScope = new DictionaryScope(new Dictionary<string, object?> { ["value"] = ToExprValue(payload, variantCase.Type, scope) });
                return AsWeight(Evaluator.Evaluate(Expr.Parse(variantCase.Weight), weightScope), $"{variant.Name}.{variantCase.Name}");
            }
            default:
                throw new ExprException($"An element of type {Codec.Describe(type)} has no weight; the elements of a 'total' array are structs, variants or bits");
        }
    }

    private static long AsWeight(object? value, string what) => value is decimal weight && weight == decimal.Truncate(weight) && weight >= 0 && weight <= int.MaxValue
        ? (long)weight
        : throw new ExprException($"The weight of {what} is {value ?? "null"}, which is not a non-negative integer");

    /// <summary>Tags as longs or strings, so that a decimal from an expression equals the long of a case.</summary>
    public static object? NormalizeTag(object? tag) => tag switch
    {
        decimal d when d == decimal.Truncate(d) && d >= long.MinValue && d <= long.MaxValue => (long)d,
        long or string => tag,
        int i => (long)i,
        _ => null,
    };
}
