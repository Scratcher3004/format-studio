using System.Text;
using System.Text.Json.Nodes;
using FormatStudio.Expressions;
using FormatStudio.Model;
using FormatStudio.Projects;

namespace FormatStudio.Simulation;

/// <summary>
/// No random value of a type fits, e.g. no element of a list with a <c>total</c> brings the weights to the total exactly. It is no
/// failure of the format: a fuzz run skips the seed.
/// </summary>
public sealed class NoRandomValueException(string message) : Exception(message);

/// <summary>
/// Generates random values that fit a type: numbers within the wire range and field constraints, short strings and
/// collections, conditions and external tags that agree with earlier fields.
/// </summary>
public sealed class RandomValues
{
    private readonly FormatProject _project;
    private readonly Random _random;
    private readonly ValueContext _context;

    public RandomValues(FormatProject project, int seed) : this(project, new Random(seed))
    {
    }

    private RandomValues(FormatProject project, Random random)
    {
        _project = project;
        _random = random;
        _context = new ValueContext(project, evaluateComputed: true);
    }

    /// <summary>Maximum number of elements in arrays, maps, strings and bytes.</summary>
    public int MaxItems { get; init; } = 4;
    /// <summary>Below this nesting depth, optional values are absent and collections empty.</summary>
    public int MaxDepth { get; init; } = 6;

    /// <summary>The depth at which a value is given up on, whatever <see cref="MaxDepth"/> says (types that contain themselves).</summary>
    private const int HardDepth = 64;

    public JsonNode? Generate(TypeRef type) => Generate(type, null, null, 0);

    /// <summary>A value inside the value of a native type (see <see cref="Natives.NativeArguments.RandomValue"/>).</summary>
    internal static JsonNode? Nested(FormatProject project, TypeRef type, Random random, int depth) =>
        new RandomValues(project, random).Generate(type, null, null, depth);

    private JsonNode? Generate(TypeRef type, FieldDef? field, StructScope? scope, int depth)
    {
        // A type that contains itself with no way out (an alias of a list of two of itself) has no value of any depth.
        if (depth > HardDepth) throw new NoRandomValueException($"{Codec.Describe(type)} is nested more than {HardDepth} levels deep: it contains itself");
        var deep = depth >= MaxDepth;
        switch (type)
        {
            case PrimitiveRef primitive:
                return Primitive(primitive.Kind, field);
            case StringRef str:
                return JsonValue.Create(RandomString(str, field, scope, deep));
            case BytesRef bytes:
            {
                var buffer = new byte[Fit(Count(bytes.Length, scope, deep, field?.MaxLength), bytes.Length, 1)];
                _random.NextBytes(buffer);
                return JsonValue.Create(Hex.Format(buffer));
            }
            case ArrayRef { Length.Kind: LengthKind.Until } until:
                return UntilArray(until, scope, deep, depth);
            case ArrayRef { Length.Kind: LengthKind.Total } total:
                return TotalArray(total, scope, depth);
            case ArrayRef array:
            {
                var count = Count(array.Length, scope, deep, field?.MaxItems, field?.MinItems);
                var items = new JsonArray();
                for (var i = 0; i < count; i++) items.Add(Generate(array.Element, null, scope, depth + 1));
                return items;
            }
            case MapRef map:
            {
                var count = Count(map.Length, scope, deep, field?.MaxItems);
                var result = new JsonArray();
                for (var i = 0; i < count; i++)
                    result.Add(new JsonObject { ["key"] = Generate(map.Key, null, scope, depth + 1), ["value"] = Generate(map.Value, null, scope, depth + 1) });
                return result;
            }
            case OptionalRef optional:
                return deep || _random.Next(3) == 0 ? null : Generate(optional.Inner, field, scope, depth + 1);
            case SizedRef { Fill: not null, Length.Kind: LengthKind.Fixed } filled when _project.Unalias(filled.Inner) is StringRef or BytesRef:
            {
                // A string or bytes in a filled region: short enough to fit, with its length prefix.
                _room = filled.Length.Fixed;
                try
                {
                    return Generate(filled.Inner, field, scope, depth + 1);
                }
                finally
                {
                    _room = null;
                }
            }
            case SizedRef sized:
                return Generate(sized.Inner, field, scope, depth + 1);
            case BitRef:
                return JsonValue.Create(_random.Next(2) == 1);
            case BitIntRef bits:
                return BitInteger(bits, field, scope);
            case BitVarRef bitvar:
                return BitVar(bitvar, field);
            case BitRegionRef region:
                // The region is no level of its own: the depth counts values.
                return Generate(region.Inner, field, scope, depth);
            case FixedPointRef fixedPoint:
            {
                var raw = Primitive(fixedPoint.Base.Kind, null);
                return JsonValues.FromDouble((double)JsonValues.Number(raw)!.Value / Math.Pow(2, fixedPoint.FractionBits));
            }
            case NativeRef native:
            {
                var bound = _project.Bind(native);
                return depth >= MaxDepth ? bound.Type.DefaultValue(bound.Args) : bound.Type.RandomValue(bound.Args, _random, depth);
            }
            case NamedRef named:
                return Named(named, field, scope, depth);
            default:
                return null;
        }
    }

    /// <summary>A number in the field's min/max, else between -1000 and 1000.</summary>
    private double RandomFloat(FieldDef? field)
    {
        var min = field?.Min is { } fieldMin ? (double)fieldMin : -1000;
        var max = field?.Max is { } fieldMax ? (double)fieldMax : Math.Max(min, 0) + 1000;
        if (field?.Min == null && max < min) min = max - 1000;
        return min + _random.NextDouble() * (max - min);
    }

    private JsonNode? Primitive(PrimitiveKind kind, FieldDef? field)
    {
        switch (kind)
        {
            case PrimitiveKind.Bool:
                return JsonValue.Create(_random.Next(2) == 1);
            case PrimitiveKind.F16:
                return JsonValue.Create((double)(Half)RandomFloat(field));
            case PrimitiveKind.F32:
                return JsonValue.Create((double)(float)RandomFloat(field));
            case PrimitiveKind.F64:
                return JsonValue.Create(RandomFloat(field));
            case PrimitiveKind.Uuid:
                return JsonValue.Create(RandomUuid());
        }

        var (min, max) = Primitives.Range(kind);
        if (field?.Min is { } fieldMin && fieldMin > min) min = Math.Ceiling(fieldMin);
        if (field?.Max is { } fieldMax && fieldMax < max) max = Math.Floor(fieldMax);
        if (min > max) return JsonValues.FromInteger(min);

        // Favour small values and the edges of the range, which are the interesting cases for varints.
        decimal value = _random.Next(6) switch
        {
            0 => min,
            1 => max,
            2 => Math.Clamp(0, min, max),
            _ => Between(Math.Max(min, -1000), Math.Min(max, 1000)),
        };
        return JsonValues.FromInteger(value);
    }

    /// <summary>A value of a bit integer within the field's min and max: the edges, zero, small numbers and random bits.</summary>
    private JsonNode BitInteger(BitIntRef bits, FieldDef? field, StructScope? scope)
    {
        var width = Codec.BitWidth(bits, scope, _context);
        if (Codec.WidthProblem(bits, width) is { } problem) throw new ExprException(problem);
        var (min, max) = Codec.BitRange(bits, (int)width);
        if (field?.Min is { } fieldMin && fieldMin > min) min = Math.Ceiling(fieldMin);
        if (field?.Max is { } fieldMax && fieldMax < max) max = Math.Floor(fieldMax);
        if (min > max) return JsonValues.FromInteger(min);
        decimal value = _random.Next(7) switch
        {
            0 => min,
            1 => max,
            2 => Math.Clamp(0, min, max),
            3 => Math.Clamp(Codec.BitValue(RandomBits((int)width), (int)width, bits), min, max),
            _ => Between(Math.Max(min, -1000), Math.Min(max, 1000)),
        };
        return JsonValues.FromInteger(value);
    }

    private ulong RandomBits(int width)
    {
        var buffer = new byte[8];
        _random.NextBytes(buffer);
        var raw = BitConverter.ToUInt64(buffer);
        return width == 64 ? raw : raw & ((1UL << width) - 1);
    }

    /// <summary>A value of a bit varint: mostly small, now and then the smallest or the largest.</summary>
    private JsonNode BitVar(BitVarRef bitvar, FieldDef? field)
    {
        var max = bitvar.Max >= 64 ? (decimal)ulong.MaxValue : (decimal)((1UL << bitvar.Max) - 1);
        var min = 0m;
        if (field?.Min is { } fieldMin && fieldMin > min) min = Math.Ceiling(fieldMin);
        if (field?.Max is { } fieldMax && fieldMax < max) max = Math.Floor(fieldMax);
        if (min > max) return JsonValues.FromInteger(min);
        decimal value = _random.Next(16) switch
        {
            0 => min,
            1 => max,
            < 4 => Between(min, Math.Min(max, 4096)),
            _ => Between(min, Math.Min(max, 20)),
        };
        return JsonValues.FromInteger(value);
    }

    private decimal Between(decimal min, decimal max)
    {
        if (min > max) return min;
        return min + Math.Floor((decimal)_random.NextDouble() * (max - min + 1));
    }

    private string RandomUuid()
    {
        var bytes = new byte[16];
        _random.NextBytes(bytes);
        var hex = Hex.Format(bytes);
        return $"{hex[..8]}-{hex[8..12]}-{hex[12..16]}-{hex[16..20]}-{hex[20..]}";
    }

    private int Count(LengthSpec length, StructScope? scope, bool deep, int? max, int? min = null)
    {
        switch (length.Kind)
        {
            case LengthKind.Fixed:
                return length.Fixed;
            case LengthKind.Expression when scope != null && !UsesEncodeComputed(length.Expression!, scope.Definition):
                try
                {
                    return (int)_context.Evaluator.EvaluateLong(Expr.Parse(length.Expression!), scope);
                }
                catch (ExprException)
                {
                    // The length depends on something generated later (e.g. a computed field): any count works.
                    break;
                }
        }

        if (deep) return min ?? 0;
        var upper = Math.Min(max ?? MaxItems, MaxItems);
        return _random.Next(Math.Min(min ?? 0, upper), upper + 1);
    }

    /// <summary>The bytes a value in a filled region may take (<see cref="Fit"/>), or null outside one.</summary>
    private int? _room;

    /// <summary>A count of units of <paramref name="unitSize"/> bytes, at most what fits the filled region with its length prefix.</summary>
    private int Fit(int count, LengthSpec length, int unitSize)
    {
        if (_room is not { } room || length.Kind == LengthKind.Fixed) return count;
        if (length.Kind is LengthKind.Default or LengthKind.Prefix) room -= Primitives.MinWireSize((length.Prefix ?? _project.Defaults.Length).Kind);
        return Math.Clamp(room / unitSize, 0, count);
    }

    private string RandomString(StringRef str, FieldDef? field, StructScope? scope, bool deep)
    {
        const string alphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_";
        var count = str.Length.Kind == LengthKind.Expression
            ? Count(str.Length, scope, deep, null)
            : _random.Next(field?.MinLength ?? 0, Math.Min(field?.MaxLength ?? 12, 12) + 1);
        if (str.Length.Kind == LengthKind.Fixed) count = str.Length.Fixed;
        count = Fit(count, str.Length, Strings.UnitSize(str.Encoding ?? _project.Defaults.String));
        var letters = alphabet;
        if (str.Padding != StringPadding.None)
        {
            // Any length that fits the field, without the pad character (which would be dropped when read).
            count = _random.Next(count / Strings.UnitSize(str.Encoding ?? _project.Defaults.String) + 1);
            letters = alphabet.Replace(str.Pad.ToString(), "");
        }

        // A fixed or computed length is exact (unless padded): max can't shorten it.
        if (str.Max is { } max && (str.Padding != StringPadding.None || str.Length.Kind is not (LengthKind.Fixed or LengthKind.Expression)))
            count = Math.Min(count, max);
        var builder = new StringBuilder(count);
        for (var i = 0; i < count; i++) builder.Append(letters[_random.Next(letters.Length)]);
        return builder.ToString();
    }

    private JsonNode? Named(NamedRef named, FieldDef? field, StructScope? scope, int depth)
    {
        switch (_project.Find(named.Name))
        {
            case AliasDef alias:
                return Generate(alias.Target, field, scope, depth);
            case StructDef structDef:
                return Struct(structDef, scope, depth, _context.Arguments(named, structDef, scope));
            case EnumDef enumDef:
                if (enumDef.Members.Count == 0) return JsonValue.Create(0);
                return JsonValue.Create(enumDef.Members[_random.Next(enumDef.Members.Count)].Name);
            case VariantDef variant:
            {
                if (variant.Cases.Count == 0) return null;
                var variantCase = variant.Cases[_random.Next(variant.Cases.Count)];
                if (named.Tag != null && scope != null)
                {
                    // External tag: pick the case selected by the earlier field, or set that field to match the case.
                    try
                    {
                        variantCase = _context.FindCase(variant, _context.Evaluator.Evaluate(Expr.Parse(named.Tag), scope)) ?? variantCase;
                    }
                    catch (ExprException)
                    {
                    }

                    if (Expr.Parse(named.Tag) is NameExpr tagField && scope.Definition.Fields.FirstOrDefault(f => f.Name == tagField.Name) is
                            { Computed: null, Const: null } tagFieldDef)
                    {
                        scope.Value[tagField.Name] = _context.CaseTag(variant, variantCase) switch
                        {
                            string text => JsonValue.Create(text),
                            long number when _project.Unalias(tagFieldDef.Type) is NamedRef tagRef && _project.Find(tagRef.Name) is EnumDef e
                                && e.FindByValue(number) is { } member => JsonValue.Create(member.Name),
                            long number => JsonValues.FromInteger(number),
                            _ => JsonValue.Create(0),
                        };
                    }
                }

                var value = variantCase.Type == null ? null : Generate(variantCase.Type, null, scope, depth + 1);
                return new JsonObject { [variantCase.Name] = value };
            }
            case BitfieldDef bitfield:
            {
                var obj = new JsonObject();
                foreach (var member in bitfield.Members)
                {
                    var bits = Math.Min(member.Bits, 62);
                    var max = member.Signed ? (1L << (bits - 1)) - 1 : (1L << bits) - 1;
                    var min = member.Signed ? -(1L << (bits - 1)) : 0;
                    obj[member.Name] = member.Type switch
                    {
                        null => JsonValue.Create(_random.NextInt64(min, max + 1)),
                        "bool" => JsonValue.Create(_random.Next(2) == 1),
                        var enumName => _project.Find(enumName) is EnumDef { Members.Count: > 0 } e
                            ? JsonValue.Create(e.Members.Where(m => m.Value >= min && m.Value <= max).Select(m => m.Name).DefaultIfEmpty(e.Members[0].Name)
                                .ElementAt(0))
                            : JsonValue.Create(0),
                    };
                }

                return obj;
            }
            default:
                return null;
        }
    }

    /// <summary>
    /// Elements for which the end condition is false, then one for which it is true. Elements are drawn at random until
    /// one fits, so a condition that is rarely true (e.g. a sentinel byte) takes a few hundred attempts.
    /// </summary>
    private JsonArray UntilArray(ArrayRef array, StructScope? scope, bool deep, int depth)
    {
        var structDef = (StructDef)_project.Find(((NamedRef)_project.Unalias(array.Element)).Name)!;
        var condition = Expr.Parse(array.Length.Expression!);
        var items = new JsonArray();
        var before = deep ? 0 : _random.Next(MaxItems);
        for (var i = 0; i <= before; i++)
        {
            var last = i == before;
            JsonNode? item = null;
            for (var attempt = 0; attempt < 2000 && item == null; attempt++)
            {
                var candidate = Generate(array.Element, null, scope, depth + 1);
                if (candidate is JsonObject obj && Ends(obj) == last) item = candidate;
            }

            if (item != null) items.Add(item);
            else if (!last) i = before - 1;
        }

        return items;

        bool Ends(JsonObject element)
        {
            try
            {
                return _context.Evaluator.EvaluateBool(condition, new StructScope(_context, structDef, element, scope));
            }
            catch (ExprException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Elements are drawn at random and kept when their weight doesn't go past the total, until it is reached exactly. When the
    /// elements that fit are too rare (nothing fits in 2000 attempts), no value fits and the seed is skipped.
    /// </summary>
    private JsonArray TotalArray(ArrayRef array, StructScope? scope, int depth)
    {
        const int maxElements = 1 << 16;
        var target = _context.Evaluator.EvaluateLong(Expr.Parse(array.Length.Expression!), scope ?? (IExprScope)new DictionaryScope([]));
        var items = new JsonArray();
        long reached = 0;
        while (reached < target)
        {
            if (items.Count >= maxElements) throw new NoRandomValueException($"More than {maxElements} elements for the total {target}");
            JsonNode? item = null;
            long weight = 0;
            for (var attempt = 0; attempt < 2000 && item == null; attempt++)
            {
                var candidate = Generate(array.Element, null, scope, depth + 1);
                try
                {
                    weight = _context.Weight(array.Element, candidate, scope);
                }
                catch (ExprException)
                {
                    continue;
                }

                if (reached + weight <= target) item = candidate;
            }

            if (item == null) throw new NoRandomValueException($"No element of {Codec.Describe(array.Element)} fits the {target - reached} that is left of the total {target}");
            items.Add(item);
            reached += weight;
        }

        return items;
    }

    private JsonObject Struct(StructDef structDef, StructScope? parent, int depth, IReadOnlyDictionary<string, object?>? arguments = null)
    {
        var obj = new JsonObject();
        var scope = new StructScope(_context, structDef, obj, parent, arguments);
        var lengthFields = LengthFieldsCache.GetValue(structDef, LengthFields);
        var decisions = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var field in structDef.Fields)
        {
            if (!field.IsInput) continue;
            if (field.If != null)
            {
                bool present;
                try
                {
                    // A condition on a computed field (e.g. "hasX" = "x != null") is decided here; encoding computes it.
                    // Fields with the same condition get the same decision.
                    if (!UsesComputed(field.If, structDef)) present = _context.Evaluator.EvaluateBool(Expr.Parse(field.If), scope);
                    else if (!decisions.TryGetValue(field.If, out present)) decisions[field.If] = present = _random.Next(2) == 0;
                }
                catch (ExprException)
                {
                    present = _random.Next(2) == 0;
                }

                if (!present) continue;
            }

            obj[field.Name] = lengthFields.TryGetValue(field.Name, out var users) && IsCounter(field.Type) && IsLength(users, scope)
                ? JsonValue.Create(SmallCount(field, scope, depth))
                : Generate(field.Type, field, scope, depth + 1);
        }

        return obj;
    }

    /// <summary>
    /// Whether the field is a length that is used: by a field that is there (its condition holds, or is not known yet), or by something
    /// that always uses it. A count that no present field takes as a length (e.g. the repeat count of a run) can be large.
    /// </summary>
    private bool IsLength(List<FieldDef>? users, StructScope scope)
    {
        if (users == null) return true;
        foreach (var user in users)
        {
            if (user.If == null) return true;
            try
            {
                if (_context.Evaluator.EvaluateBool(Expr.Parse(user.If), scope)) return true;
            }
            catch (ExprException)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>An integer, also of bits, that counts: its random values are kept small when others use them as lengths.</summary>
    private bool IsCounter(TypeRef type) => _project.Unalias(type) switch
    {
        PrimitiveRef primitive => Primitives.IsInteger(primitive.Kind),
        BitVarRef or BitIntRef => true,
        _ => false,
    };

    /// <summary>
    /// A small count. Bit integers have a range of their own and keep to the field's min and max (a count that must be 1 or more),
    /// numbers as before.
    /// </summary>
    private int SmallCount(FieldDef field, StructScope scope, int depth)
    {
        var count = depth + 1 >= MaxDepth ? 0 : _random.Next(MaxItems + 1);
        decimal low, high;
        switch (_project.Unalias(field.Type))
        {
            case BitIntRef bits:
            {
                var width = Codec.BitWidth(bits, scope, _context);
                if (Codec.WidthProblem(bits, width) is { } problem) throw new ExprException(problem);
                (low, high) = Codec.BitRange(bits, (int)width);
                break;
            }
            case BitVarRef bitvar:
                (low, high) = (0, bitvar.Max >= 64 ? ulong.MaxValue : (1UL << bitvar.Max) - 1);
                break;
            default:
                return count;
        }

        if (field.Min is { } min && min > low) low = Math.Ceiling(min);
        if (field.Max is { } max && max < high) high = Math.Floor(max);
        return (int)Math.Max(low, Math.Min(Math.Min(count, MaxItems + 0m), high));
    }

    private static bool UsesComputed(string expression, StructDef structDef) =>
        Expr.Parse(expression).Names().Any(name => structDef.Fields.Any(f => f.Name == name && f.Computed != null));

    /// <summary>
    /// Whether the expression uses a computed field that only encoding calculates. A virtual field is calculated from the fields
    /// before it whenever it is read, so a length that uses one is known while the value is made up.
    /// </summary>
    private static bool UsesEncodeComputed(string expression, StructDef structDef) =>
        Expr.Parse(expression).Names().Any(name => structDef.Fields.Any(f => f.Name == name && f.Computed != null && !f.Virtual));

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<StructDef, Dictionary<string, List<FieldDef>?>> LengthFieldsCache = new();

    /// <summary>
    /// Fields used in length expressions; their random values are kept small. The value is the fields that take it as a length, so
    /// that it can be large while none of them is there (e.g. the repeat count of a run, which is the length of a list of values
    /// only in another kind of node), or null if it is always used (a bit width, or the length of a virtual field).
    /// </summary>
    private static Dictionary<string, List<FieldDef>?> LengthFields(StructDef structDef)
    {
        var uses = new Dictionary<string, List<FieldDef>?>(StringComparer.Ordinal);
        foreach (var field in structDef.Fields) Collect(field.Type, field);
        // A virtual field used as a length is calculated from other fields: those stay small as well.
        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var field in structDef.Fields.Where(f => f.Virtual && f.Computed != null && uses.ContainsKey(f.Name)))
            {
                if (!Expr.TryParse(field.Computed!, out var computed, out _)) continue;
                foreach (var name in computed!.Names())
                {
                    changed |= !uses.TryGetValue(name, out var known) || known != null;
                    uses[name] = null;
                }
            }
        }

        return uses;

        void Use(IEnumerable<string> names, FieldDef? user)
        {
            foreach (var name in names)
            {
                if (user == null || user.If == null) uses[name] = null;
                else if (!uses.TryGetValue(name, out var users)) uses[name] = [user];
                else users?.Add(user);
            }
        }

        void Collect(TypeRef type, FieldDef user)
        {
            var length = type switch
            {
                ArrayRef array => array.Length,
                MapRef map => map.Length,
                StringRef str => str.Length,
                BytesRef bytes => bytes.Length,
                SizedRef sized => sized.Length,
                _ => null,
            };
            if (length?.Expression is { } expression && Expr.TryParse(expression, out var parsed, out _))
                Use(parsed!.Names(), user);
            if (type is OptionalRef optional) Collect(optional.Inner, user);
            if (type is SizedRef inner) Collect(inner.Inner, user);
            if (type is BitRegionRef region) Collect(region.Inner, user);
            if (type is BitIntRef { LiteralWidth: null } bits && Expr.TryParse(bits.WidthExpr, out var width, out _)) Use(width!.Names(), null);
            if (type is ArrayRef element) Collect(element.Element, user);
        }
    }
}
