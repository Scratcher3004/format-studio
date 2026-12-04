using System.Globalization;
using System.Text;
using FormatStudio.Codegen.Java;
using FormatStudio.Model;
using FormatStudio.Projects;

namespace FormatStudio.Codegen.Memory;

internal sealed class JavaMemoryEmitter(FormatProject project, IReadOnlySet<string> skipped, string package, bool widen)
    : MemoryEmitter(project, skipped)
{
    /// <summary>Names of the generated methods that aren't accessors of a field.</summary>
    private static readonly HashSet<string> Reserved = ["writeConstants", "sizeOf", "u8", "u16", "u32"];

    protected override string Generator => JavaMemoryGenerator.GeneratorName;

    private string PathOf(string name) => $"{package.Replace('.', '/')}/{name}.java";

    // ------------------------------------------------------------------ names and types

    internal static string Method(FieldDef field) => Reserved.Contains(field.Name) ? field.Name + "_" : JavaEmitter.Id(field.Name);

    private static string Capitalized(string name) => char.ToUpperInvariant(name[0]) + name[1..];

    /// <summary><c>sourceOffset</c> → <c>SOURCE_OFFSET</c>.</summary>
    internal static string Constant(string name)
    {
        var result = new StringBuilder();
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (i > 0 && char.IsUpper(c) && name[i - 1] != '_' &&
                (!char.IsUpper(name[i - 1]) || i + 1 < name.Length && char.IsLower(name[i + 1])))
                result.Append('_');
            result.Append(char.ToUpperInvariant(c));
        }

        return result.ToString();
    }

    private static bool IsOpen(EnumDef enumDef) => enumDef.Flags || enumDef.AllowUnknown;

    /// <summary>The Java type of the bits in memory.</summary>
    private static string RawType(PrimitiveKind kind) => kind switch
    {
        PrimitiveKind.Bool => "boolean",
        PrimitiveKind.U8 or PrimitiveKind.I8 => "byte",
        PrimitiveKind.U16 or PrimitiveKind.I16 or PrimitiveKind.F16 => "short",
        PrimitiveKind.U32 or PrimitiveKind.I32 => "int",
        PrimitiveKind.U64 or PrimitiveKind.I64 => "long",
        PrimitiveKind.F32 => "float",
        _ => "double",
    };

    /// <summary>The Java type of numbers (not of closed enums).</summary>
    private string NumberType(PrimitiveKind kind) => kind switch
    {
        PrimitiveKind.F16 => "float",
        PrimitiveKind.U8 or PrimitiveKind.U16 when widen => "int",
        PrimitiveKind.U32 when widen => "long",
        _ => RawType(kind),
    };

    private string ValueType(ScalarType type) => type.Enum is { } enumDef && !IsOpen(enumDef) ? enumDef.Name : NumberType(type.Kind);

    private static string LayoutName(ScalarType type) =>
        Primitives.Name(type.Kind).ToUpperInvariant() + (type.Endian == Endian.Big && type.Size > 1 ? "_BE" : "");

    private static string LayoutDeclaration(ScalarType type)
    {
        var raw = RawType(type.Kind);
        var (carrier, value) = (Capitalized(raw), "JAVA_" + raw.ToUpperInvariant());
        var kind = "ValueLayout.Of" + (raw == "int" ? "Int" : carrier);
        if (type.Size == 1) return $"private static final {kind} {LayoutName(type)} = ValueLayout.{value};";
        var order = type.Endian == Endian.Big ? "BIG_ENDIAN" : "LITTLE_ENDIAN";
        return $"private static final {kind} {LayoutName(type)} = ValueLayout.{value}_UNALIGNED.withOrder(ByteOrder.{order});";
    }

    // ------------------------------------------------------------------ one struct

    /// <summary>What the file of a struct needs, collected while its members are written.</summary>
    private sealed class StructFile
    {
        public SortedDictionary<string, ScalarType> Layouts { get; } = new(StringComparer.Ordinal);
        public SortedSet<string> Helpers { get; } = new(StringComparer.Ordinal);
        public bool Memory { get; set; }
        public bool Indices { get; set; }

        public string Layout(ScalarType type)
        {
            Layouts[LayoutName(type)] = type;
            return LayoutName(type);
        }
    }

    private string Read(ScalarType type, string offset, StructFile file)
    {
        file.Memory = true;
        var raw = $"memory.get({file.Layout(type)}, {offset})";
        if (type.Enum is { } enumDef && !IsOpen(enumDef))
        {
            CheckMembersFit(enumDef, type.Kind);
            var number = type.Kind switch
            {
                PrimitiveKind.U8 => $"Byte.toUnsignedLong({raw})",
                PrimitiveKind.U16 => $"Short.toUnsignedLong({raw})",
                PrimitiveKind.U32 => $"Integer.toUnsignedLong({raw})",
                _ => raw,
            };
            return $"{enumDef.Name}.fromValue({number})";
        }

        return type.Kind switch
        {
            PrimitiveKind.F16 => $"Float.float16ToFloat({raw})",
            PrimitiveKind.U8 when widen => $"Byte.toUnsignedInt({raw})",
            PrimitiveKind.U16 when widen => $"Short.toUnsignedInt({raw})",
            PrimitiveKind.U32 when widen => $"Integer.toUnsignedLong({raw})",
            _ => raw,
        };
    }

    private string Raw(ScalarType type, string value, StructFile file)
    {
        if (type.Enum is { } enumDef && !IsOpen(enumDef))
        {
            CheckMembersFit(enumDef, type.Kind);
            return RawType(type.Kind) == "long" ? $"{value}.value" : $"({RawType(type.Kind)}) {value}.value";
        }

        if (type.Kind == PrimitiveKind.F16) return $"Float.floatToFloat16({value})";
        if (!widen || type.Kind is not (PrimitiveKind.U8 or PrimitiveKind.U16 or PrimitiveKind.U32)) return value;
        var name = Primitives.Name(type.Kind);
        file.Helpers.Add(name);
        return $"{name}({value})";
    }

    private static string Helper(string name)
    {
        var (raw, parameter, bits) = name switch { "u8" => ("byte", "int", 8), "u16" => ("short", "int", 16), _ => ("int", "long", 32) };
        return $$"""
            private static {{raw}} {{name}}({{parameter}} value) {
                if (value >>> {{bits}} != 0) throw new IllegalArgumentException(value + " doesn't fit {{name}}");
                return ({{raw}}) value;
            }
        """;
    }

    /// <summary>The literal of a <c>const</c> field's bits.</summary>
    private static string RawLiteral(FieldDef field, ScalarType type)
    {
        var number = ConstNumber(field, type);
        var invariant = CultureInfo.InvariantCulture;
        return type.Kind switch
        {
            PrimitiveKind.Bool => number != 0 ? "true" : "false",
            PrimitiveKind.F16 => $"(short) 0x{BitConverter.HalfToUInt16Bits((Half)(double)number):x4}",
            PrimitiveKind.F32 => $"Float.intBitsToFloat(0x{BitConverter.SingleToUInt32Bits((float)number):x8})",
            PrimitiveKind.F64 => $"Double.longBitsToDouble(0x{BitConverter.DoubleToUInt64Bits((double)number):x16}L)",
            PrimitiveKind.U64 or PrimitiveKind.I64 => Bits(number).ToString(invariant) + "L",
            PrimitiveKind.U32 or PrimitiveKind.I32 => unchecked((int)Bits(number)).ToString(invariant),
            PrimitiveKind.U16 or PrimitiveKind.I16 => $"(short) {unchecked((short)Bits(number)).ToString(invariant)}",
            _ => $"(byte) {unchecked((sbyte)Bits(number)).ToString(invariant)}",
        };
    }

    private static bool HasConstants(MemoryType type) => type switch
    {
        NestedType nested => nested.Struct.Fields.Any(f => f.Definition.Const != null || HasConstants(f.Type)),
        FixedArrayType array => HasConstants(array.Element),
        _ => false,
    };

    /// <summary>The offset of an element and the parameters and checks of its indices.</summary>
    private static (string Parameters, List<string> Checks, string Offset) Indexed(string start, IReadOnlyList<(string? Length, long Stride)> dimensions)
    {
        var parameters = new StringBuilder();
        var checks = new List<string>();
        var offset = new StringBuilder(start);
        for (var i = 0; i < dimensions.Count; i++)
        {
            var name = dimensions.Count == 1 ? "index" : "index" + i.ToString(CultureInfo.InvariantCulture);
            parameters.Append(", int ").Append(name);
            checks.Add($"Objects.checkIndex({name}, {dimensions[i].Length ?? "Integer.MAX_VALUE"});");
            offset.Append(CultureInfo.InvariantCulture, $" + {name} * {dimensions[i].Stride}L");
        }

        return (parameters.ToString(), checks, offset.ToString());
    }

    private static void Block(CodeWriter w, string header, IEnumerable<string> lines)
    {
        w.Line();
        w.OpenInline(header);
        foreach (var line in lines) w.Line(line);
        w.Close();
    }

    private static void Doc(CodeWriter w, string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var lines = text.Replace("*/", "*&#47;").Replace("\r", "").Trim().Split('\n');
        if (lines.Length == 1)
        {
            w.Line($"/** {lines[0]} */");
            return;
        }

        w.Line("/**");
        foreach (var line in lines) w.Line(" * " + line);
        w.Line(" */");
    }

    protected override void Struct(MemoryStruct layout)
    {
        var definition = layout.Definition;
        var file = new StructFile();
        var constants = new CodeWriter();
        var members = new CodeWriter();
        var write = new List<string>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        constants.Indent();
        members.Indent();

        string Offset(FieldDef field, long offset)
        {
            var constant = Constant(field.Name);
            if (!names.Add(constant)) throw new CodegenException($"Two fields are named {constant} as a constant");
            constants.Line($"public static final long OFFSET_{constant} = {offset};");
            return $"at + OFFSET_{constant}";
        }

        foreach (var field in layout.Fields)
        {
            var name = Method(field.Definition);
            var start = Offset(field.Definition, field.Offset);
            var constant = Constant(field.Definition.Name);
            var (leaf, lengths) = MemoryLayouts.Flatten(field.Type);
            var dimensions = new List<(string?, long)>();
            var stride = field.Type.Size;
            foreach (var length in lengths)
            {
                stride /= length;
                dimensions.Add((length.ToString(CultureInfo.InvariantCulture), stride));
            }

            var count = lengths.Aggregate(1L, (product, length) => product * length);
            if (lengths.Count > 0) constants.Line($"public static final int COUNT_{constant} = {count};");

            Element(members, file, field.Definition, name, leaf, dimensions, start, field.Definition.Const != null);
            if (lengths.Count > 0 && Bulk(leaf) is { } bulk)
                BulkCopies(members, file, name, bulk, start, $"COUNT_{constant}", "");

            if (field.Definition.Const != null)
            {
                var scalar = (ScalarType)field.Type;
                write.Add($"memory.set({file.Layout(scalar)}, {start}, {RawLiteral(field.Definition, scalar)});");
                file.Memory = true;
            }
            else if (leaf is NestedType nested && HasConstants(nested))
            {
                var type = nested.Struct.Definition.Name;
                write.Add(lengths.Count == 0
                    ? $"{type}.writeConstants(memory, {start});"
                    : $"for (int i = 0; i < COUNT_{constant}; i++) {type}.writeConstants(memory, {start} + i * {leaf.Size}L);");
                file.Memory = true;
            }
        }

        if (layout.Tail is { } tail)
        {
            var name = Method(tail.Definition);
            var start = Offset(tail.Definition, tail.Offset);
            var constant = Constant(tail.Definition.Name);
            constants.Line($"/** Bytes of one element of the runtime array. */");
            constants.Line($"public static final long STRIDE_{constant} = {tail.Element.Size};");
            var (leaf, lengths) = MemoryLayouts.Flatten(tail.Element);
            var dimensions = new List<(string?, long)> { (null, tail.Element.Size) };
            var stride = tail.Element.Size;
            foreach (var length in lengths)
            {
                stride /= length;
                dimensions.Add((length.ToString(CultureInfo.InvariantCulture), stride));
            }

            Element(members, file, tail.Definition, name, leaf, dimensions, start, false);
            if (Bulk(leaf) is { } bulk)
            {
                var inner = lengths.Aggregate(1L, (product, length) => product * length);
                BulkCopies(members, file, name, bulk, start, inner == 1 ? "count" : $"Math.multiplyExact(count, {inner})", ", int count");
            }

            if (leaf is NestedType nested && HasConstants(nested))
                Output.Diagnostics.Warning($"{definition.QualifiedName}: writeConstants doesn't write those in the runtime array {tail.Definition.Name}",
                    definition.Source);

            Block(members, "public static long sizeOf(int count)",
                ["Objects.checkIndex(count, Integer.MAX_VALUE);", $"return SIZE + count * STRIDE_{constant};"]);
            file.Indices = true;
        }

        if (write.Count > 0)
        {
            members.Line();
            members.Line($"/** Writes the fields of the {definition.Name} at {{@code at}} which always have the same value. */");
            members.OpenInline("public static void writeConstants(MemorySegment memory, long at)");
            foreach (var line in write) members.Line(line);
            members.Close();
        }

        var w = new CodeWriter();
        w.Line(JavaGenerator.FileMarker);
        w.Line($"package {package};");
        w.Line();
        if (file.Memory || write.Count > 0) w.Line("import java.lang.foreign.MemorySegment;");
        if (file.Layouts.Count > 0) w.Line("import java.lang.foreign.ValueLayout;");
        if (file.Layouts.Values.Any(t => t.Size > 1)) w.Line("import java.nio.ByteOrder;");
        if (file.Indices) w.Line("import java.util.Objects;");
        w.Line();
        Doc(w, (definition.Doc is { } doc ? doc.Trim() + "\n" : "") +
               $"A {definition.Name} in memory: the methods read and write the one which starts at byte {{@code at}} of a segment.");
        w.OpenInline($"public final class {definition.Name}");
        var text = new StringBuilder(w.ToString());
        var head = new CodeWriter();
        head.Indent();
        head.Line(layout.Tail != null ? "/** Bytes before the runtime array. */" : $"/** Bytes of a {definition.Name}. */");
        head.Line($"public static final long SIZE = {layout.Size};");
        head.Line("/** What std430 wants offsets of it to be a multiple of. */");
        head.Line($"public static final long ALIGNMENT = {layout.Alignment};");
        text.Append(head);
        text.Append(constants);
        if (file.Layouts.Count > 0)
        {
            var layouts = new CodeWriter();
            layouts.Indent();
            layouts.Line();
            foreach (var type in file.Layouts.Values) layouts.Line(LayoutDeclaration(type));
            text.Append(layouts);
        }

        var constructor = new CodeWriter();
        constructor.Indent();
        Block(constructor, $"private {definition.Name}()", []);
        text.Append(constructor);
        text.Append(members);
        foreach (var helper in file.Helpers) text.Append('\n').Append(Helper(helper)).Append('\n');
        text.Append("}\n");
        Output.Files.Add(new GeneratedFile(PathOf(definition.Name), text.ToString(), definition.QualifiedName));
    }

    /// <summary>The accessors of one value of a field: of the field itself, or of an element of its arrays.</summary>
    private void Element(CodeWriter w, StructFile file, FieldDef field, string name, MemoryType leaf,
        IReadOnlyList<(string? Length, long Stride)> dimensions, string start, bool constant)
    {
        var (parameters, checks, offset) = Indexed(start, dimensions);
        if (checks.Count > 0) file.Indices = true;
        w.Line();
        Doc(w, field.Doc);
        if (leaf is NestedType nested)
        {
            w.OpenInline($"public static long {name}(long at{parameters})");
            foreach (var check in checks) w.Line(check);
            w.Line($"return {offset};");
            w.Close();
            return;
        }

        var scalar = (ScalarType)leaf;
        w.OpenInline($"public static {ValueType(scalar)} {name}(MemorySegment memory, long at{parameters})");
        foreach (var check in checks) w.Line(check);
        w.Line($"return {Read(scalar, offset, file)};");
        w.Close();
        if (constant) return;
        Block(w, $"public static void {name}(MemorySegment memory, long at{parameters}, {ValueType(scalar)} value)",
            [.. checks, $"memory.set({file.Layout(scalar)}, {offset}, {Raw(scalar, "value", file)});"]);
        file.Memory = true;
    }

    /// <summary>Arrays of numbers can be copied as a whole; bools and closed enums can't.</summary>
    private static ScalarType? Bulk(MemoryType leaf) =>
        leaf is ScalarType { Kind: not PrimitiveKind.Bool } scalar && (scalar.Enum == null || IsOpen(scalar.Enum)) ? scalar : null;

    private void BulkCopies(CodeWriter w, StructFile file, string name, ScalarType type, string start, string count, string countParameter)
    {
        var layout = file.Layout(type);
        file.Memory = true;
        var half = type.Kind == PrimitiveKind.F16;
        var array = (half ? "float" : RawType(type.Kind)) + "[]";
        var put = $"put{Capitalized(name)}";
        var read = $"read{Capitalized(name)}";
        w.Line();
        w.Line($"/** Copies from {{@code source}} into the whole of {name}{(countParameter == "" ? "" : ", its first count elements")}. */");
        w.OpenInline($"public static void {put}(MemorySegment memory, long at, {array} source, int sourceIndex{countParameter})");
        if (half)
        {
            w.OpenInline($"for (int i = 0; i < {count}; i++)");
            w.Line($"memory.set({layout}, {start} + i * 2L, Float.floatToFloat16(source[sourceIndex + i]));");
            w.Close();
        }
        else
        {
            w.Line($"MemorySegment.copy(source, sourceIndex, memory, {layout}, {start}, {count});");
        }

        w.Close();
        w.Line();
        w.OpenInline($"public static void {read}(MemorySegment memory, long at, {array} target, int targetIndex{countParameter})");
        if (half)
        {
            w.OpenInline($"for (int i = 0; i < {count}; i++)");
            w.Line($"target[targetIndex + i] = Float.float16ToFloat(memory.get({layout}, {start} + i * 2L));");
            w.Close();
        }
        else
        {
            w.Line($"MemorySegment.copy(memory, {layout}, {start}, target, targetIndex, {count});");
        }

        w.Close();
    }

    protected override void Enum(EnumDef enumDef)
    {
        var w = new CodeWriter();
        w.Line(JavaGenerator.FileMarker);
        w.Line($"package {package};");
        w.Line();
        Doc(w, enumDef.Doc);
        var invariant = CultureInfo.InvariantCulture;
        if (IsOpen(enumDef))
        {
            var declared = enumDef.Type.Kind;
            var type = !Primitives.IsVariable(declared) ? NumberType(declared)
                : enumDef.Members.All(m => m.Value is >= int.MinValue and <= int.MaxValue) ? "int" : "long";
            w.OpenInline($"public final class {enumDef.Name}");
            foreach (var member in enumDef.Members)
            {
                Doc(w, member.Doc);
                var literal = type switch
                {
                    "long" => member.Value.ToString(invariant) + "L",
                    "int" => unchecked((int)member.Value).ToString(invariant),
                    _ => $"({type}) {member.Value.ToString(invariant)}",
                };
                w.Line($"public static final {type} {Member(member.Name)} = {literal};");
            }

            Block(w, $"private {enumDef.Name}()", []);
            w.Close();
        }
        else
        {
            w.OpenInline($"public enum {enumDef.Name}");
            for (var i = 0; i < enumDef.Members.Count; i++)
            {
                var member = enumDef.Members[i];
                Doc(w, member.Doc);
                w.Line($"{Member(member.Name)}({member.Value.ToString(invariant)}L){(i == enumDef.Members.Count - 1 ? ";" : ",")}");
            }

            if (enumDef.Members.Count == 0) throw new CodegenException("An enum without members has no values");
            w.Line();
            w.Line("/** The value in memory. */");
            w.Line("public final long value;");
            w.Line();
            w.Line($"private static final {enumDef.Name}[] MEMBERS = values();");
            Block(w, $"{enumDef.Name}(long value)", ["this.value = value;"]);
            w.Line();
            w.Line("/** @throws IllegalArgumentException for a value without a member */");
            w.OpenInline($"public static {enumDef.Name} fromValue(long value)");
            w.OpenInline($"for ({enumDef.Name} member : MEMBERS)");
            w.Line("if (member.value == value) return member;");
            w.Close();
            w.Line($"throw new IllegalArgumentException(\"Unknown {enumDef.Name} value \" + value);");
            w.Close();
            w.Close();
        }

        Output.Files.Add(new GeneratedFile(PathOf(enumDef.Name), w.ToString(), enumDef.QualifiedName));
    }

    /// <summary>The Java name of an enum member.</summary>
    internal static string Member(string name) => name is "value" or "MEMBERS" ? name + "_" : JavaEmitter.Id(name);
}
