using FormatStudio.Model;
using FormatStudio.Projects;

namespace FormatStudio.Validation;

/// <summary>What a type is made of on the wire.</summary>
public enum TypeDomain
{
    /// <summary>Nothing of its own: a struct without wire fields, which fits both.</summary>
    None,
    /// <summary>Bits (<c>bit</c>, <c>{uint: n}</c>, <c>{bitvar: g}</c>, ...): only valid inside a bit region.</summary>
    Bit,
    /// <summary>Whole bytes, also a bit region itself (it starts and ends at a byte).</summary>
    Byte,
    /// <summary>Both, which no struct or variant can have.</summary>
    Mixed,
}

/// <summary>
/// The mode analysis of a project: whether a type is read and written in bits (inside a bit region) or in bytes. A struct is one or
/// the other (virtual fields have no wire and don't count), a variant too (its tag and cases), an alias is its target, a bit region
/// is bytes, and the arrays of bits are bits as long as their length is no byte prefix.
/// </summary>
public sealed class Domains(FormatProject project)
{
    private readonly Dictionary<TypeDef, TypeDomain> _definitions = [];
    private readonly HashSet<TypeDef> _busy = [];

    /// <summary>Whether the definition is made of bits, so that it is only read and written inside a bit region.</summary>
    public bool IsBit(TypeDef definition) => Of(definition) == TypeDomain.Bit;

    public static TypeDomain Combine(TypeDomain a, TypeDomain b) => a == b || b == TypeDomain.None ? a : a == TypeDomain.None ? b : TypeDomain.Mixed;

    public TypeDomain Of(TypeRef type) => Of(type, 0);

    private TypeDomain Of(TypeRef type, int depth)
    {
        if (depth > 64) return TypeDomain.None;
        switch (type)
        {
            case BitRef or BitIntRef or BitVarRef:
                return TypeDomain.Bit;
            case ArrayRef array:
                // A length prefix, or reading to the end or a condition, is bytes; the others only count.
                return array.Length.Kind is LengthKind.Fixed or LengthKind.Expression or LengthKind.Total
                    ? Of(array.Element, depth + 1)
                    : Combine(TypeDomain.Byte, Of(array.Element, depth + 1));
            case NamedRef named:
                return project.Find(named.Name) is { } definition ? Of(definition) : TypeDomain.None;
            default:
                return TypeDomain.Byte;
        }
    }

    public TypeDomain Of(TypeDef definition)
    {
        if (_definitions.TryGetValue(definition, out var known)) return known;
        // A definition that contains itself decides by its other parts.
        if (!_busy.Add(definition)) return TypeDomain.None;
        try
        {
            var domain = definition switch
            {
                StructDef structDef => structDef.Fields.Where(f => !f.Virtual).Aggregate(TypeDomain.None, (acc, f) => Combine(acc, Of(f.Type))),
                VariantDef variant => variant.Cases.Where(c => c.Type != null).Aggregate(variant.Tag is { } tag ? Of(tag) : TypeDomain.None,
                    (acc, c) => Combine(acc, Of(c.Type!))),
                AliasDef alias => Of(alias.Target),
                _ => TypeDomain.Byte,
            };
            return _definitions[definition] = domain;
        }
        finally
        {
            _busy.Remove(definition);
        }
    }

    /// <summary>Whether the type has a bit region in it (also through the definitions it names), which can't be inside another.</summary>
    public bool HasRegion(TypeRef type) => HasRegion(type, [], 0);

    private bool HasRegion(TypeRef type, HashSet<TypeDef> seen, int depth)
    {
        if (depth > 64) return false;
        switch (type)
        {
            case BitRegionRef:
                return true;
            case ArrayRef array:
                return HasRegion(array.Element, seen, depth + 1);
            case OptionalRef optional:
                return HasRegion(optional.Inner, seen, depth + 1);
            case SizedRef sized:
                return HasRegion(sized.Inner, seen, depth + 1);
            case MapRef map:
                return HasRegion(map.Key, seen, depth + 1) || HasRegion(map.Value, seen, depth + 1);
            case NamedRef named when project.Find(named.Name) is { } definition && seen.Add(definition):
                return definition switch
                {
                    StructDef structDef => structDef.Fields.Any(f => HasRegion(f.Type, seen, depth + 1)),
                    VariantDef variant => variant.Cases.Any(c => c.Type != null && HasRegion(c.Type, seen, depth + 1)),
                    AliasDef alias => HasRegion(alias.Target, seen, depth + 1),
                    _ => false,
                };
            default:
                return false;
        }
    }

    public static string Name(TypeDomain domain) => domain switch
    {
        TypeDomain.Bit => "bit",
        TypeDomain.Byte => "byte",
        TypeDomain.Mixed => "mixed",
        _ => "neutral",
    };
}
