using FormatStudio.Model;
using FormatStudio.Projects;

namespace FormatStudio.Codegen.Memory;

/// <summary>How a value lies in memory: a fixed number of bytes.</summary>
/// <param name="Alignment">What std430 wants the value's offset to be a multiple of: the size of its widest scalar.</param>
public abstract record MemoryType(long Size, int Alignment);

/// <summary>A fixed width primitive, which may hold the values of an enum.</summary>
public sealed record ScalarType(PrimitiveKind Kind, Endian Endian, EnumDef? Enum = null) : MemoryType(Bytes(Kind), Bytes(Kind))
{
    private static int Bytes(PrimitiveKind kind) => Primitives.MinWireSize(kind);
}

public sealed record NestedType(MemoryStruct Struct) : MemoryType(Struct.Size, Struct.Alignment);

public sealed record FixedArrayType(MemoryType Element, int Count) : MemoryType(Element.Size * Count, Element.Alignment);

public sealed record MemoryField(FieldDef Definition, long Offset, MemoryType Type);

/// <summary>The elements after the other fields of a struct (<c>T[eof]</c>), as many as there is room for.</summary>
public sealed record RuntimeArray(FieldDef Definition, long Offset, MemoryType Element);

/// <summary>The fields of a struct at their offsets.</summary>
/// <param name="Size">The bytes of the struct; of one with a runtime array, those before the array.</param>
public sealed record MemoryStruct(StructDef Definition, IReadOnlyList<MemoryField> Fields, RuntimeArray? Tail, long Size, int Alignment);

/// <summary>
/// Lays out structs as memory instead of a stream: every value has a fixed size and lies at a fixed offset, one field
/// after the other as on the wire, so that code can read and write it in place. The memory generators share it.
/// </summary>
public sealed class MemoryLayouts(FormatProject project)
{
    private readonly Dictionary<StructDef, MemoryStruct> _structs = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<StructDef> _open = new(ReferenceEqualityComparer.Instance);

    /// <exception cref="CodegenException">The struct has no fixed layout.</exception>
    public MemoryStruct Of(StructDef definition)
    {
        if (_structs.TryGetValue(definition, out var known)) return known;
        if (!_open.Add(definition)) throw new CodegenException($"{definition.Name} contains itself, so it has no size");
        try
        {
            return _structs[definition] = Lay(definition);
        }
        finally
        {
            _open.Remove(definition);
        }
    }

    private MemoryStruct Lay(StructDef definition)
    {
        if (definition.Params.Count > 0) throw new CodegenException("Memory layouts don't support struct parameters");
        if (definition.Fields.Count == 0) throw new CodegenException("A memory layout needs at least one field");
        var fields = new List<MemoryField>();
        RuntimeArray? tail = null;
        long offset = 0;
        var alignment = 1;
        for (var i = 0; i < definition.Fields.Count; i++)
        {
            var field = definition.Fields[i];
            if (field.Type is AlignRef) throw Unsupported(field, "is an align field; a memory layout has no padding of its own, declare it as a field (e.g. u8[4])");
            if (field.If != null) throw Unsupported(field, "is conditional ('if'), but every field of a memory layout is always there");
            if (field.Computed != null) throw Unsupported(field, "is computed; memory layouts only hold stored and const values");

            if (project.Unalias(field.Type) is ArrayRef { Length.Kind: LengthKind.Eof } runtime)
            {
                if (i != definition.Fields.Count - 1) throw Unsupported(field, "is a runtime array (eof), which has to be the last field");
                if (field.Const != null) throw Unsupported(field, "can't be const");
                var element = TypeOf(runtime.Element, field);
                tail = new RuntimeArray(field, offset, element);
                alignment = Math.Max(alignment, element.Alignment);
                break;
            }

            var type = TypeOf(field.Type, field);
            if (field.Const != null && type is not ScalarType) throw Unsupported(field, "is const, which only single numbers, bools and enums can be");
            fields.Add(new MemoryField(field, offset, type));
            offset += type.Size;
            alignment = Math.Max(alignment, type.Alignment);
        }

        return new MemoryStruct(definition, fields, tail, offset, alignment);
    }

    private MemoryType TypeOf(TypeRef reference, FieldDef field)
    {
        switch (project.Unalias(reference))
        {
            case PrimitiveRef primitive:
                return Scalar(primitive, null, field);
            case NamedRef named:
                if (named.Tag != null || named.Arguments.Count > 0) throw Unsupported(field, "passes a tag or arguments, which memory layouts don't support");
                var definition = project.Find(named.Name) ?? throw Unsupported(field, $"has the unknown type {named.Name}");
                if (definition.Owner != null) throw Unsupported(field, $"uses {definition.QualifiedName}: memory layouts don't support library definitions");
                switch (definition)
                {
                    case EnumDef enumDef:
                        return Scalar(named.As ?? enumDef.Type, enumDef, field);
                    case StructDef structDef when named.As == null:
                        var nested = Of(structDef);
                        if (nested.Tail != null) throw Unsupported(field, $"holds {structDef.Name}, whose runtime array leaves it without a size");
                        return new NestedType(nested);
                    default:
                        throw Unsupported(field, $"uses the {definition.Kind} {definition.Name}, which memory layouts don't support");
                }

            case ArrayRef { Length.Kind: LengthKind.Fixed } array:
                return Fixed(TypeOf(array.Element, field), array.Length.Fixed, field);
            case BytesRef { Length.Kind: LengthKind.Fixed } bytes:
                return Fixed(new ScalarType(PrimitiveKind.U8, project.Defaults.Endian), bytes.Length.Fixed, field);
            case var other:
                throw Unsupported(field, $"has the type {other}, which has no fixed size");
        }
    }

    private ScalarType Scalar(PrimitiveRef primitive, EnumDef? enumDef, FieldDef field)
    {
        if (primitive.Kind is PrimitiveKind.U24 or PrimitiveKind.I24 or PrimitiveKind.U40 or PrimitiveKind.I40)
            throw Unsupported(field, $"has the type {primitive}: an odd-width integer has no aligned memory layout");
        if (Primitives.IsVariable(primitive.Kind) || primitive.Kind == PrimitiveKind.Uuid)
            throw Unsupported(field, enumDef != null
                ? $"holds {enumDef.Name} as {primitive}: give it a fixed width integer type (type or as)"
                : $"has the type {primitive}, which memory layouts don't support");
        return new ScalarType(primitive.Kind, primitive.Endian ?? project.Defaults.Endian, enumDef);
    }

    private static FixedArrayType Fixed(MemoryType element, int count, FieldDef field)
    {
        if (count <= 0) throw Unsupported(field, "is an array without elements");
        return new FixedArrayType(element, count);
    }

    private static CodegenException Unsupported(FieldDef field, string what) => new($"The field {field.Name} {what}");

    /// <summary>
    /// Why a struct doesn't lie the same way in a std430 buffer of a shader, or null when it does: std430 moves members
    /// to a multiple of their alignment and rounds the size of structs up to theirs. Nothing is padded on its own, the
    /// definitions have to say where padding goes.
    /// </summary>
    public static string? Std430Problem(MemoryStruct layout)
    {
        foreach (var field in layout.Fields)
        {
            if (field.Offset % field.Type.Alignment != 0)
                return Misplaced(field.Definition, field.Offset, field.Type.Alignment);
            if (Inner(field.Type) is { } nested && Std430Problem(nested) is { } problem)
                return $"The field {field.Definition.Name} holds {nested.Definition.Name}: {problem}";
        }

        if (layout.Tail is { } tail)
        {
            if (tail.Offset % tail.Element.Alignment != 0)
                return Misplaced(tail.Definition, tail.Offset, tail.Element.Alignment);
            return Inner(tail.Element) is { } element && Std430Problem(element) is { } problem
                ? $"The field {tail.Definition.Name} holds {element.Definition.Name}: {problem}"
                : null;
        }

        var rest = layout.Size % layout.Alignment;
        return rest == 0 ? null
            : $"The size of {layout.Definition.Name}, {layout.Size} bytes, isn't a multiple of its std430 alignment {layout.Alignment}: " +
              $"add {layout.Alignment - rest} bytes of padding at the end";
    }

    private static string Misplaced(FieldDef field, long offset, int alignment) =>
        $"The field {field.Name} is at offset {offset}, but std430 needs a multiple of {alignment}: " +
        $"add {alignment - offset % alignment} bytes of padding before it";

    private static MemoryStruct? Inner(MemoryType type) => type switch
    {
        NestedType nested => nested.Struct,
        FixedArrayType array => Inner(array.Element),
        _ => null,
    };

    /// <summary>The innermost element of (nested) fixed arrays, with the length of each, outermost first.</summary>
    public static (MemoryType Leaf, IReadOnlyList<int> Lengths) Flatten(MemoryType type)
    {
        var lengths = new List<int>();
        while (type is FixedArrayType array)
        {
            lengths.Add(array.Count);
            type = array.Element;
        }

        return (type, lengths);
    }
}
