using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FormatStudio.Model;
using FormatStudio.Natives;
using FormatStudio.Projects;

namespace FormatStudio.Codegen.C;

/// <summary>
/// C syntax for the <see cref="CodeEmitter"/>. Each definition is a header (the type and the prototypes) and a source file
/// (<c>Name_read</c>, <c>Name_write</c>). C has no exceptions, generics or garbage: failures are kept by the reader or
/// writer (<c>fs_reader</c>, <c>fs_writer</c>, which then do nothing), arrays and optional values are allocated from the
/// reader's arena, and optional (and conditional) values are pointers that are NULL when missing.
/// </summary>
internal sealed partial class CEmitter(FormatProject project, COptions options) : CodeEmitter(project, options.Exclude)
{
    /// <summary>Parameters of structs that the generated functions use themselves.</summary>
    private static readonly HashSet<string> ReservedParameters = ["reader", "writer", "result", "value", "raw"];

    /// <summary>What a header or source file needs from other types, collected while its code is generated.</summary>
    private sealed class Usage
    {
        /// <summary>Headers of types used by value: they have to be complete.</summary>
        public SortedSet<string> Includes { get; } = new(StringComparer.Ordinal);

        /// <summary>Types only pointed to: declared, not included (so that types containing each other work).</summary>
        public SortedSet<string> Forwards { get; } = new(StringComparer.Ordinal);

        /// <summary>The headers of <see cref="Forwards"/>, which source files include.</summary>
        public SortedSet<string> PointerHeaders { get; } = new(StringComparer.Ordinal);

        /// <summary>Headers of the runtime files of native types.</summary>
        public SortedSet<string> Natives { get; } = new(StringComparer.Ordinal);

        /// <summary>Typedefs of arrays and map entries, dependencies first.</summary>
        public List<(string Name, string Text)> Containers { get; } = [];
    }

    private Usage _usage = new();

    /// <summary>
    /// What a target of an assignment points to while a struct is read: fields behind a pointer (conditional ones, and ones
    /// of types that contain themselves) are allocated when they are assigned.
    /// </summary>
    private readonly Dictionary<string, (string Pointer, string Type)> _pointerTargets = new(StringComparer.Ordinal);

    private readonly List<GeneratedFile> _sources = [];
    private HashSet<string>? _cycles;

    protected override string Generator => "c";

    protected override string Marker => CGenerator.FileMarker;

    protected override string NativeNamespace => options.Prefix;

    /// <summary>Where the runtime header is, as the files of native types (in <c>natives/</c>) include it.</summary>
    protected override string RuntimeNamespace => "../" + RuntimeHeader;

    protected override string ReaderTypeName => "fs_reader";

    protected override string WriterTypeName => "fs_writer";

    protected override string ExceptionTypeName => "fs_error";

    protected override string NativeFilePath(string fileName) => $"natives/{fileName}";

    protected override string PathOf(TypeDef definition) => HeaderName(definition);

    private string RuntimeHeader => options.RuntimeFolder.Length == 0 ? "formatstudio.h" : $"{options.RuntimeFolder}/formatstudio.h";

    private string RegistryName => options.Prefix + options.Registry;

    // ------------------------------------------------------------------ names

    private static string Id(string name) => CNames.Identifier(name);

    private static string Identifier(string text) => IdentifierCharacters().Replace(text, "_");

    [GeneratedRegex("[^A-Za-z0-9_]+")]
    private static partial Regex IdentifierCharacters();

    /// <summary>The C name of a definition (see <see cref="CNames"/>).</summary>
    private string CName(TypeDef definition) => CNames.TypeName(Project, definition, options.Prefix);

    private string HeaderName(TypeDef definition) => CName(definition) + ".h";

    private static string SourceName(string header) => header[..^2] + ".c";

    protected override string MemberName(string name, string owner) => Id(name);

    /// <summary>The member of a variant's case; <c>kind</c> is the variant's own.</summary>
    private static string CaseMember(string name) => name == "kind" ? "kind_" : Id(name);

    // ------------------------------------------------------------------ types

    /// <summary>The C generator doesn't implement the 24 and 40 bit integers yet; definitions that use them are reported.</summary>
    private static CodegenException OddWidth(PrimitiveKind kind) =>
        new($"{Primitives.Name(kind)} is not supported by the c generator yet");

    /// <summary>The runtime method name of a primitive (see <see cref="CodeEmitter.Method"/>); unsupported kinds are rejected.</summary>
    private new string Method(PrimitiveRef primitive) =>
        primitive.Kind is PrimitiveKind.U24 or PrimitiveKind.I24 or PrimitiveKind.U40 or PrimitiveKind.I40
            ? throw OddWidth(primitive.Kind)
            : base.Method(primitive);

    private static string PrimitiveType(PrimitiveKind kind) => kind switch
    {
        PrimitiveKind.U24 or PrimitiveKind.I24 or PrimitiveKind.U40 or PrimitiveKind.I40 => throw OddWidth(kind),
        PrimitiveKind.Bool => "bool",
        PrimitiveKind.U8 => "uint8_t",
        PrimitiveKind.I8 => "int8_t",
        PrimitiveKind.U16 or PrimitiveKind.F16 => "uint16_t",
        PrimitiveKind.I16 => "int16_t",
        PrimitiveKind.U32 or PrimitiveKind.VarUInt32 => "uint32_t",
        PrimitiveKind.I32 or PrimitiveKind.VarInt32 or PrimitiveKind.ZigZag32 => "int32_t",
        PrimitiveKind.U64 or PrimitiveKind.VarUInt64 => "uint64_t",
        PrimitiveKind.I64 or PrimitiveKind.VarInt64 or PrimitiveKind.ZigZag64 => "int64_t",
        PrimitiveKind.F32 => "float",
        PrimitiveKind.F64 => "double",
        _ => "fs_uuid",
    };

    /// <summary>The C type of a value; <paramref name="byValue"/> says whether the type has to be complete where it is used.</summary>
    private string Type(TypeRef type, bool byValue = true) => type switch
    {
        PrimitiveRef primitive => PrimitiveType(primitive.Kind),
        StringRef => "fs_string",
        BytesRef => "fs_bytes",
        NativeRef native => NativeType(native),
        ArrayRef array => ArrayOf(Type(array.Element, false)),
        MapRef map => MapOf(Type(map.Key, false), Type(map.Value, false)),
        OptionalRef optional => Pointer(Type(optional.Inner, false)),
        SizedRef sized => Type(sized.Inner, byValue),
        FixedPointRef => "double",
        NamedRef named when BoundType(named) is { } bound => Bound(named, bound),
        NamedRef named => Definition(named.Name) is AliasDef alias && !IsExcluded(alias) ? Type(alias.Target, byValue) : Use(Definition(named.Name), byValue),
        _ => throw new CodegenException($"Unsupported type {type}"),
    };

    private string NativeType(NativeRef native)
    {
        var (codegen, args) = Native(native);
        UseFiles(codegen);
        return NativeTemplate(codegen.Type, args, new Dictionary<string, string>());
    }

    private string Bound(NamedRef named, string type)
    {
        if (Binding(named) is { } codegen) UseFiles(codegen);
        return type;
    }

    /// <summary>The headers among the runtime files of a native type or binding are included by the code that uses it.</summary>
    private void UseFiles(NativeCodegen codegen)
    {
        foreach (var file in codegen.Files ?? [])
        {
            if (file.Name.EndsWith(".h", StringComparison.Ordinal)) _usage.Natives.Add(NativeFilePath(file.Name));
        }
    }

    /// <summary>Notes that the current file uses a definition, and returns its C name.</summary>
    private string Use(TypeDef definition, bool byValue)
    {
        var header = HeaderName(definition);
        var generated = definition is StructDef or VariantDef or BitfieldDef && !IsExcluded(definition) && !IsBound(definition);
        // A type that isn't generated is declared by hand: include it, we can't declare it.
        if (byValue || !generated)
        {
            _usage.Includes.Add(header);
        }
        else
        {
            _usage.Forwards.Add(CName(definition));
            _usage.PointerHeaders.Add(header);
        }

        return CName(definition);
    }

    /// <summary>A pointer to a type: <c>Foo *</c>, <c>Foo **</c>.</summary>
    private static string Pointer(string type) => type.EndsWith('*') ? type + "*" : type + " *";

    /// <summary>A declaration of a name of a type, the <c>*</c> of pointers next to the name.</summary>
    private static string Declare(string type, string name) => type.EndsWith('*') ? type + name : $"{type} {name}";

    private static string Mangle(string type) => Identifier(type.Replace("*", "ptr")).Trim('_');

    /// <summary>An array type of the element type: a pointer and a length, defined where it is first needed.</summary>
    private string ArrayOf(string element)
    {
        var name = $"{options.Prefix}{Mangle(element)}_array";
        Register(name, $"typedef struct {{ {Declare(Pointer(element), "items")}; size_t length; }} {name};");
        return name;
    }

    /// <summary>A map type: the keys and the values in two arrays of the same length (so that a value may be a type that contains the map).</summary>
    private string MapOf(string key, string value)
    {
        var name = $"{options.Prefix}{Mangle(key)}_{Mangle(value)}_map";
        Register(name, $"typedef struct {{ {Declare(Pointer(key), "keys")}; {Declare(Pointer(value), "values")}; size_t length; }} {name};");
        return name;
    }

    private void Register(string name, string text)
    {
        if (_usage.Containers.All(c => c.Name != name)) _usage.Containers.Add((name, text));
    }

    /// <summary>Types that contain themselves by value can't be members of themselves: their members are pointers.</summary>
    private bool IsBoxed(TypeRef type)
    {
        var resolved = Unalias(type);
        while (resolved is SizedRef sized) resolved = Unalias(sized.Inner);
        if (resolved is not NamedRef named) return false;
        var definition = Definition(named.Name);
        return definition is StructDef or VariantDef && !IsBound(definition) && (_cycles ??= SelfContainingTypes()).Contains(definition.QualifiedName);
    }

    private enum Storage
    {
        /// <summary>The value itself.</summary>
        Value,
        /// <summary>A pointer, NULL when the value is missing: optional and conditional fields.</summary>
        Nullable,
        /// <summary>A pointer that is never NULL: a type that contains itself (the field is the pointed-to value).</summary>
        Boxed,
    }

    private Storage StorageOf(FieldDef field) =>
        field.If != null || Unalias(field.Type) is OptionalRef ? Storage.Nullable : field.IsInput && IsBoxed(field.Type) ? Storage.Boxed : Storage.Value;

    private bool IsOptional(TypeRef type) => Unalias(type) is OptionalRef;

    private string FieldType(FieldDef field) => StorageOf(field) switch
    {
        Storage.Boxed => Pointer(Type(field.Type, false)),
        Storage.Nullable when !IsOptional(field.Type) => Pointer(Type(field.Type, false)),
        _ => Type(field.Type),
    };

    /// <summary>
    /// How the generated function reaches a field: <paramref name="selector"/> is <c>result.</c> or <c>value-&gt;</c>. Fields
    /// that aren't stored are locals. Fields behind a pointer are registered for <see cref="Assign"/>.
    /// </summary>
    private string Access(FieldDef field, string selector)
    {
        var raw = field.IsInput ? selector + MemberName(field.Name, "") : "__f_" + field.Name;
        switch (StorageOf(field))
        {
            case Storage.Boxed:
                var target = $"(*{raw})";
                _pointerTargets[target] = (raw, Type(field.Type));
                return target;
            case Storage.Nullable when !IsOptional(field.Type):
                _pointerTargets[raw] = (raw, Type(field.Type));
                return raw;
            default:
                return raw;
        }
    }

    // ------------------------------------------------------------------ text

    /// <summary>A C string literal of the UTF-8 bytes of a text (octal escapes for everything but plain ASCII).</summary>
    private static string CString(string text)
    {
        var builder = new StringBuilder("\"");
        foreach (var b in Encoding.UTF8.GetBytes(text))
        {
            switch (b)
            {
                case (byte)'"':
                    builder.Append("\\\"");
                    break;
                case (byte)'\\':
                    builder.Append("\\\\");
                    break;
                case (byte)'?':
                    builder.Append("\\?");
                    break;
                case >= 0x20 and < 0x7F:
                    builder.Append((char)b);
                    break;
                default:
                    builder.Append('\\').Append(System.Convert.ToString(b, 8).PadLeft(3, '0'));
                    break;
            }
        }

        return builder.Append('"').ToString();
    }

    private static string IntLiteral(decimal value) =>
        value > long.MaxValue ? $"UINT64_C({value.ToString(CultureInfo.InvariantCulture)})"
        : value == long.MinValue ? "(-INT64_C(9223372036854775807) - 1)"
        : value < 0 ? $"(-INT64_C({(-value).ToString(CultureInfo.InvariantCulture)}))"
        : $"INT64_C({value.ToString(CultureInfo.InvariantCulture)})";

    private static string What(Context context) => context.Field?.Name ?? "value";

    private static string Escape(string text) => text.Replace("*/", "* /");

    private static void Doc(CodeWriter w, string? doc, params string?[] remarks)
    {
        var lines = new List<string>();
        if (doc != null) lines.AddRange(doc.Split('\n').Select(Escape));
        var parts = remarks.Where(r => r != null).ToList();
        if (parts.Count > 0) lines.Add(Escape(string.Join(" ", parts)));
        if (lines.Count == 1)
        {
            w.Line($"/** {lines[0]} */");
        }
        else if (lines.Count > 1)
        {
            w.Line("/**");
            foreach (var line in lines) w.Line((" * " + line).TrimEnd());
            w.Line(" */");
        }
    }

    // ------------------------------------------------------------------ files

    private void BeginFile()
    {
        _usage = new Usage();
        _pointerTargets.Clear();
    }

    private string Preamble()
    {
        var builder = new StringBuilder();
        builder.Append(CGenerator.FileMarker).Append('\n');
        builder.Append($"// Generated by format-studio from project '{Project.Settings.Name}'{(Project.Settings.Version != null ? $" ({Project.Settings.Version})" : "")}.\n");
        builder.Append("// Do not edit: change the format definitions and regenerate.\n");
        return builder.ToString();
    }

    private static void Containers(StringBuilder builder, IEnumerable<(string Name, string Text)> containers)
    {
        foreach (var (name, text) in containers)
        {
            builder.Append($"#ifndef FS_TYPE_{name}\n#define FS_TYPE_{name}\n{text}\n#endif\n\n");
        }
    }

    /// <summary>A header: the guard, what the code needs (includes, declarations, array types), and the body.</summary>
    private string HeaderFile(TypeDef definition, Usage usage, CodeWriter body)
    {
        var name = CName(definition);
        var builder = new StringBuilder(Preamble());
        builder.Append($"#ifndef FS_GEN_{name}_H\n#define FS_GEN_{name}_H\n\n");
        builder.Append($"#include \"{RuntimeHeader}\"\n");
        foreach (var native in usage.Natives) builder.Append($"#include \"{native}\"\n");
        foreach (var include in usage.Includes.Where(i => i != HeaderName(definition))) builder.Append($"#include \"{include}\"\n");
        builder.Append('\n');
        var forwards = usage.Forwards.ToList();
        if (definition is StructDef or VariantDef or BitfieldDef) forwards.Add(name);
        foreach (var forward in forwards.Distinct().Order(StringComparer.Ordinal)) builder.Append($"typedef struct {forward} {forward};\n");
        builder.Append('\n');
        Containers(builder, usage.Containers);
        builder.Append(body);
        builder.Append($"\n#endif\n");
        return builder.ToString();
    }

    /// <summary>The source file of a definition: its header, every header its code needs, and the code.</summary>
    private void QueueSource(TypeDef definition, Usage header, Usage source, CodeWriter body)
    {
        var builder = new StringBuilder(Preamble());
        builder.Append($"#include \"{HeaderName(definition)}\"\n");
        var includes = header.Includes.Concat(header.PointerHeaders).Concat(source.Includes).Concat(source.PointerHeaders)
            .Concat(header.Natives).Concat(source.Natives).Distinct().Where(i => i != HeaderName(definition)).Order(StringComparer.Ordinal);
        foreach (var include in includes) builder.Append($"#include \"{include}\"\n");
        builder.Append('\n');
        var defined = header.Containers.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        Containers(builder, source.Containers.Where(c => !defined.Contains(c.Name)));
        builder.Append(body);
        _sources.Add(new GeneratedFile(SourceName(HeaderName(definition)), builder.ToString(), definition.QualifiedName));
    }

    protected override void Finish()
    {
        foreach (var source in _sources) Output.Files.Add(source);
        if (Project.Packets.Any()) Registry();
        if (!options.IncludeRuntime) return;
        foreach (var (file, text) in CGenerator.RuntimeSources())
            Output.Files.Add(new GeneratedFile(options.RuntimeFolder.Length == 0 ? file : $"{options.RuntimeFolder}/{file}", text));
    }

    // ------------------------------------------------------------------ expression syntax

    protected override string Null => "NULL";

    protected override string NumberLiteral(decimal value) => IntLiteral(value);

    protected override string FloatLiteral(double value)
    {
        var text = value.ToString("R", CultureInfo.InvariantCulture);
        return text.Contains('.') || text.Contains('E') || text.Contains('e') ? text : text + ".0";
    }

    protected override string StringLiteral(string text) => $"FS_STR({CString(text)})";

    protected override string TextConcat(string left, string right) =>
        throw new CodegenException("Text concatenation in expressions is not supported by the C generator");

    protected override Value EnumConstant(EnumDef enumDef, string member)
    {
        var access = $"{CName(enumDef)}_{member}";
        return new Value($"(int64_t){access}", access, ValueKind.Number, new NamedRef(enumDef.QualifiedName));
    }

    protected override string Convert(string access, ValueKind kind, TypeRef declared, bool mayBeNull)
    {
        var value = mayBeNull ? $"(*{access})" : access;
        var half = Unalias(declared) is PrimitiveRef { Kind: PrimitiveKind.F16 };
        var number = kind switch
        {
            ValueKind.Bool => value,
            ValueKind.Float => half ? $"fs_f16_to_f64({value})" : $"(double){value}",
            _ => $"(int64_t){value}",
        };
        if (!mayBeNull) return number;
        var zero = kind switch { ValueKind.Bool => "false", ValueKind.Float => "0.0", _ => "INT64_C(0)" };
        return $"({access} != NULL ? {number} : {zero})";
    }

    protected override string IndexAccess(string target, string index) => $"{target}.items[{index}]";

    protected override string Length(Value value) =>
        value.MayBeNull ? $"({value.Raw} != NULL ? (int64_t){value.Raw}->length : INT64_C(0))" : $"(int64_t){value.Raw}.length";

    /// <summary>Strings are UTF-8 in memory, whatever their encoding on the wire.</summary>
    protected override string ByteLength(Value value) => Length(value);

    private static CodegenException NotSupported(string function) => new($"{function}() is not supported by the c generator yet");

    protected override string Min(IReadOnlyList<Value> values) => throw NotSupported("min");

    protected override string Max(IReadOnlyList<Value> values) => throw NotSupported("max");

    protected override string BitLength(string value) => throw NotSupported("bitlen");

    protected override string TagNumber(Value value) => value.MayBeNull ? $"(int64_t){value.Raw}->kind" : $"(int64_t){value.Raw}.kind";

    protected override string TagText(VariantDef variant, Value value) =>
        $"{CName(variant)}_tag_of({value.Raw}{(value.MayBeNull ? "->" : ".")}kind)";

    protected override string TextCompare(string left, string right, string op) =>
        op == "==" ? $"fs_string_eq({left}, {right})" : $"(!fs_string_eq({left}, {right}))";

    // ------------------------------------------------------------------ enums and bit fields

    protected override string Enum(EnumDef enumDef)
    {
        BeginFile();
        var name = CName(enumDef);
        var w = new CodeWriter();
        Doc(w, enumDef.Doc, enumDef.Title != null ? $"Schema name: {enumDef.Title}." : null, $"Default wire type: {enumDef.Type}.");
        w.Line($"typedef {PrimitiveType(enumDef.Type.Kind)} {name};");
        foreach (var member in enumDef.Members)
        {
            Doc(w, member.Doc, member.Title != null ? $"Schema name: {member.Title}." : null);
            w.Line($"#define {name}_{member.Name} (({name}){IntLiteral(member.Value)})");
        }

        if (options.ValidateEnums && !enumDef.AllowUnknown && !enumDef.Flags)
        {
            w.Line();
            w.Line($"/** Whether a value is one of the members. */");
            w.OpenInline($"static inline bool {name}_is_defined({name} value)");
            w.OpenInline("switch (value)");
            foreach (var member in enumDef.Members.DistinctBy(m => m.Value)) w.Line($"case {name}_{member.Name}:");
            w.Line("    return true;");
            w.Line("default:");
            w.Line("    return false;");
            w.Close();
            w.Close();
        }

        return HeaderFile(enumDef, _usage, w);
    }

    private string BitMemberType(BitFieldMember member) => member.Type switch
    {
        "bool" => "bool",
        null => (member.Signed, member.Bits) switch
        {
            (true, <= 32) => "int32_t",
            (true, _) => "int64_t",
            (false, <= 32) => "uint32_t",
            _ => "uint64_t",
        },
        var enumName => Type(new NamedRef(enumName)),
    };

    protected override string Bitfield(BitfieldDef bitfield)
    {
        var name = CName(bitfield);
        BeginFile();
        var h = new CodeWriter();
        Doc(h, bitfield.Doc, $"Packed into {bitfield.Base}.");
        h.OpenInline($"struct {name}");
        foreach (var member in bitfield.Members) h.Line($"{BitMemberType(member)} {MemberName(member.Name, bitfield.Name)};");
        h.Close(";");
        h.Line();
        h.Line($"{name} {name}_read(fs_reader *reader);");
        h.Line($"void {name}_write(fs_writer *writer, const {name} *value);");
        var header = _usage;

        BeginFile();
        var c = new CodeWriter();
        var layout = Simulation.Bitfields.Layout(bitfield).ToList();
        var baseType = PrimitiveType(bitfield.Base.Kind);
        c.OpenInline($"{name} {name}_read(fs_reader *reader)");
        c.Line($"uint64_t raw = (uint64_t){ReadPrimitive(bitfield.Base, c, Context.Empty)};");
        c.Line($"{name} result = {{0}};");
        foreach (var (member, shift) in layout)
        {
            var mask = member.Bits >= 64 ? "UINT64_MAX" : $"UINT64_C(0x{(1UL << member.Bits) - 1:X})";
            var field = MemberName(member.Name, bitfield.Name);
            var value = member.Signed
                ? $"(int64_t)(raw << {64 - shift - member.Bits}) >> {64 - member.Bits}"
                : $"(raw >> {shift}) & {mask}";
            c.Line(member.Type switch
            {
                "bool" => $"result.{field} = ((raw >> {shift}) & 1) != 0;",
                null => $"result.{field} = ({BitMemberType(member)})({value});",
                var enumName => $"result.{field} = ({Type(new NamedRef(enumName))})({value});",
            });
        }

        c.Line("return result;");
        c.Close();
        c.Line();
        c.OpenInline($"void {name}_write(fs_writer *writer, const {name} *value)");
        c.Line("uint64_t raw = 0;");
        foreach (var (member, shift) in layout)
        {
            var mask = member.Bits >= 64 ? "UINT64_MAX" : $"UINT64_C(0x{(1UL << member.Bits) - 1:X})";
            var field = MemberName(member.Name, bitfield.Name);
            var value = member.Type switch
            {
                "bool" => $"(value->{field} ? UINT64_C(1) : UINT64_C(0))",
                null when member.Signed => $"(uint64_t)(int64_t)value->{field}",
                null => $"(uint64_t)value->{field}",
                _ => $"(uint64_t)(int64_t)value->{field}",
            };
            c.Line($"raw |= ({value} & {mask}) << {shift};");
        }

        WritePrimitiveValue(bitfield.Base, $"({baseType})raw", c, Context.Empty);
        c.Close();
        QueueSource(bitfield, header, _usage, c);
        return HeaderFile(bitfield, header, h);
    }

    // ------------------------------------------------------------------ structs

    protected override string Struct(StructDef structDef)
    {
        var name = CName(structDef);
        BeginFile();
        var h = new CodeWriter();
        var remarks = new List<string?>
        {
            structDef.Title != null ? $"Schema name: {structDef.Title}." : null,
            structDef.IsPacket ? $"Packet id {structDef.IdText}." : null,
        };
        Doc(h, structDef.Doc, remarks.ToArray());
        if (structDef.IsPacket)
        {
            if (!structDef.HasId) throw new CodegenException("A packet needs an id");
            h.Line(structDef.TextId != null ? $"#define {name}_ID {CString(structDef.TextId)}" : $"#define {name}_ID {structDef.Id}u");
            h.Line();
        }

        h.OpenInline($"struct {name}");
        var inputs = structDef.Fields.Where(f => f.IsInput).ToList();
        foreach (var field in inputs)
        {
            Doc(h, field.Doc, field.Title != null ? $"Schema name: {field.Title}." : null, $"Wire: {Describe(field.Type)}.",
                field.If != null ? $"Only present if {field.If}; NULL when it isn't." : IsOptional(field.Type) ? "NULL when it is missing." : null);
            h.Line($"{Declare(FieldType(field), MemberName(field.Name, structDef.Name))};");
        }

        // C has no empty structs.
        if (inputs.Count == 0) h.Line("char empty_;");
        h.Close(";");
        h.Line();
        h.Line($"{name} {name}_read(fs_reader *reader{ParameterList(structDef)});");
        h.Line($"void {name}_write(fs_writer *writer, const {name} *value{ParameterList(structDef)});");
        var header = _usage;

        BeginFile();
        var c = new CodeWriter();
        c.OpenInline($"{name} {name}_read(fs_reader *reader{ParameterList(structDef)})");
        foreach (var parameter in structDef.Params) c.Line($"(void){ParameterName(parameter.Name)};");
        if (structDef.Fields.Count == 0) c.Line("(void)reader;");
        c.Line($"{name} result = {{0}};");
        ReadFields(structDef, c, f => Access(f, "result."));
        c.Line("return result;");
        c.Close();
        c.Line();
        c.OpenInline($"void {name}_write(fs_writer *writer, const {name} *value{ParameterList(structDef)})");
        foreach (var parameter in structDef.Params) c.Line($"(void){ParameterName(parameter.Name)};");
        if (inputs.Count == 0) c.Line("(void)value;");
        if (structDef.Fields.Count == 0) c.Line("(void)writer;");
        WriteFields(structDef, c, f => Access(f, "value->"));
        c.Close();
        QueueSource(structDef, header, _usage, c);
        return HeaderFile(structDef, header, h);
    }

    protected override void DeclareLocal(FieldDef field, string name, CodeWriter w)
    {
        w.Line($"{Declare(FieldType(field), name)} = {{0}};");
        // A field that isn't stored may only be read for its value, or not at all.
        w.Line($"(void){name};");
    }

    private static CodegenException AlignNotSupported() => new("align is not supported by the c generator yet");

    protected override void ReadMark(string name, string reader, CodeWriter w) => throw AlignNotSupported();

    protected override void WriteMark(string name, string writer, CodeWriter w) => throw AlignNotSupported();

    protected override void ReadAlign(string reader, string mark, int to, string fillBytes, bool strict, int? max, CodeWriter w) => throw AlignNotSupported();

    protected override void WriteAlign(string writer, string mark, int to, string fillBytes, int? max, CodeWriter w) => throw AlignNotSupported();

    private static CodegenException MeasureNotSupported(string what) => new($"{what} is not supported by the c generator yet");

    protected override void MeasureBegin(string buffer, string writer, CodeWriter w) => throw MeasureNotSupported("sizeof() and crc32()");

    protected override void MeasureEnd(string buffer, string encoded, bool crc, CodeWriter w) => throw MeasureNotSupported("sizeof() and crc32()");

    protected override string ByteCount(string encoded) => throw MeasureNotSupported("sizeof()");

    protected override string Crc32(string encoded) => throw MeasureNotSupported("crc32()");

    protected override void CheckComputedValue(StructDef structDef, FieldDef field, string actual, string expected, CodeWriter w) =>
        throw MeasureNotSupported("verify");

    protected override void OpenIf(string condition, CodeWriter w) => w.OpenInline($"if ({condition})");

    protected override void Assign(string target, string value, CodeWriter w)
    {
        if (!_pointerTargets.TryGetValue(target, out var pointer))
        {
            w.Line($"{target} = {value};");
            return;
        }

        w.Line($"{pointer.Pointer} = ({Pointer(pointer.Type)})fs_reader_alloc(reader, sizeof({pointer.Type}));");
        w.Line($"if ({pointer.Pointer} != NULL) *{pointer.Pointer} = {value};");
    }

    /// <summary>A value of a numeric field for comparisons: the field's own, or what a pointer points to (the check says it is there).</summary>
    private (string Guard, string Value) Present(FieldDef field, string value) =>
        StorageOf(field) == Storage.Nullable ? ($"{value} != NULL && ", $"(*{value})") : ("", value);

    protected override void CheckConstant(StructDef structDef, FieldDef field, string value, CodeWriter w)
    {
        var constant = Constant(field);
        var (guard, deref) = Present(field, value);
        var differs = Unalias(field.Type) is StringRef ? $"!fs_string_eq({deref}, {constant})" : $"{deref} != {constant}";
        w.Line($"if ({guard}{differs}) fs_reader_fail(reader, {CString($"{structDef.Name}.{field.Name} must be {field.Const!.ToJsonString()}")});");
    }

    protected override void CheckRange(StructDef structDef, FieldDef field, string value, CodeWriter w)
    {
        if (!options.ValidateRanges || Unalias(field.Type) is not PrimitiveRef { Kind: not PrimitiveKind.Uuid and not PrimitiveKind.Bool } primitive) return;
        var (guard, deref) = Present(field, value);
        var number = primitive.Kind == PrimitiveKind.F16 ? $"fs_f16_to_f64({deref})" : $"(double){deref}";
        var checks = new List<string>();
        if (field.Min is { } min) checks.Add($"{number} < {FloatLiteral((double)min)}");
        if (field.Max is { } max) checks.Add($"{number} > {FloatLiteral((double)max)}");
        w.Line($"if ({guard}({string.Join(" || ", checks)})) fs_reader_fail(reader, {CString($"{structDef.Name}.{field.Name} is out of range")});");
    }

    protected override string Constant(FieldDef field)
    {
        var resolved = Unalias(field.Type);
        var constant = field.Const!;
        switch (resolved)
        {
            case NamedRef named when Definition(named.Name) is EnumDef enumDef:
                var memberName = constant.GetValueKind() == JsonValueKind.String ? constant.GetValue<string>() : null;
                if (memberName != null && enumDef.FindByName(memberName) != null) return $"{CName(enumDef)}_{memberName}";
                return $"(({CName(enumDef)}){IntLiteral(Simulation.JsonValues.Number(constant) ?? 0)})";
            case PrimitiveRef { Kind: PrimitiveKind.Bool }:
                return constant.GetValueKind() == JsonValueKind.True ? "true" : "false";
            case PrimitiveRef { Kind: PrimitiveKind.F16 }:
                return $"fs_f64_to_f16({FloatLiteral(Simulation.JsonValues.Double(constant) ?? 0)})";
            case PrimitiveRef { Kind: PrimitiveKind.F32 or PrimitiveKind.F64 } primitive:
                return $"(({PrimitiveType(primitive.Kind)}){FloatLiteral(Simulation.JsonValues.Double(constant) ?? 0)})";
            case PrimitiveRef { Kind: not PrimitiveKind.Uuid } primitive:
                return $"(({PrimitiveType(primitive.Kind)}){IntLiteral(Simulation.JsonValues.Number(constant) ?? 0)})";
            case StringRef:
                return StringLiteral(constant.ToString());
            default:
                throw new CodegenException($"A const of type {Describe(field.Type)} is not supported");
        }
    }

    protected override void DeclareComputed(FieldDef field, string name, string code, ValueKind kind, CodeWriter w)
    {
        var type = Type(field.Type);
        var init = Unalias(field.Type) switch
        {
            PrimitiveRef { Kind: PrimitiveKind.Bool } => kind == ValueKind.Bool ? code : $"({code} != 0)",
            PrimitiveRef { Kind: PrimitiveKind.F16 } => $"fs_f64_to_f16((double)({(kind == ValueKind.Bool ? $"{code} ? 1 : 0" : code)}))",
            _ when kind == ValueKind.Bool => $"({type})({code} ? 1 : 0)",
            _ => $"({type})({code})",
        };
        w.Line($"{Declare(type, name)} = {init};");
    }

    protected override string RequirePresent(StructDef structDef, FieldDef field, string value, CodeWriter w)
    {
        var message = CString($"{structDef.Name}.{field.Name} is required when {field.If!}");
        if (IsOptional(field.Type))
        {
            w.Line($"if ({value} == NULL) fs_writer_fail(writer, {message});");
            return value;
        }

        // A copy, so that writing goes on (and does nothing) after the failure.
        var present = Temp("value");
        w.Line($"{Declare(Type(field.Type), present)} = {{0}};");
        w.Line($"if ({value} == NULL) fs_writer_fail(writer, {message});");
        w.Line($"else {present} = *{value};");
        return present;
    }

    // ------------------------------------------------------------------ struct parameters

    protected override string ParameterName(string name) => Id(ReservedParameters.Contains(name) ? name + "_" : name);

    protected override string ParameterType(TypeRef type) => Type(type);

    protected override string ReadWithParameters(StructDef structDef, string arguments, CodeWriter w, Context context) =>
        $"{CName(structDef)}_read({context.Reader}{arguments})";

    protected override void WriteWithParameters(StructDef structDef, string value, string arguments, CodeWriter w, Context context) =>
        w.Line($"{CName(structDef)}_write({context.Writer}, &({value}){arguments});");

    // ------------------------------------------------------------------ reading values

    protected override string ReadLengthPrefix(PrimitiveRef prefix, Context context) => $"fs_read_{Method(prefix).ToLowerInvariant()}({context.Reader})";

    protected override string CheckCount(string raw, int minSize, int? max, CodeWriter w, Context context)
    {
        var count = Temp("count");
        w.Line($"size_t {count} = fs_check_count({context.Reader}, {raw}, {minSize}, {(max != null ? max.Value.ToString(CultureInfo.InvariantCulture) : "FS_NO_MAX")});");
        return count;
    }

    protected override string ReadPrimitive(PrimitiveRef primitive, CodeWriter w, Context context) =>
        $"fs_read_{Method(primitive).ToLowerInvariant()}({context.Reader})";

    private string WireEncoding(StringRef str) => (str.Encoding ?? Project.Defaults.String) switch
    {
        StringEncoding.Utf8 => "FS_UTF8",
        StringEncoding.Ascii => "FS_ASCII",
        StringEncoding.Latin1 => "FS_LATIN1",
        var other => throw new CodegenException($"String encoding {Dsl.TypeExpressions.EncodingName(other)} is not supported by the C generator"),
    };

    protected override string ReadString(StringRef str, CodeWriter w, Context context)
    {
        var read = ReadText(str, w, context);
        if (str.Max is not { } max) return read;
        var text = Temp("text");
        w.Line($"fs_string {text} = {read};");
        w.Line($"if (fs_string_utf16_length({text}) > {max}) fs_reader_failf({context.Reader}, \"{What(context)} has %zu characters, more than {max}\", fs_string_utf16_length({text}));");
        return text;
    }

    private string ReadText(StringRef str, CodeWriter w, Context context)
    {
        var reader = context.Reader;
        var encoding = WireEncoding(str);
        var strict = options.ValidateStrings ? "true" : "false";
        var count = str.Length.Kind is LengthKind.Zero or LengthKind.Eof ? null : ReadCount(str.Length, w, context, 1, StringByteLimit(str));
        if (str.Padding == StringPadding.Terminated)
        {
            var check = options.ValidateStrings && StrictPadding(str) ? "true" : "false";
            return $"fs_read_string_terminated({reader}, {count}, {encoding}, {strict}, {check})";
        }

        if (str.Padding == StringPadding.Padded)
            return $"fs_read_string_padded({reader}, {count}, {PadByte(str)}, {encoding}, {strict})";
        return str.Length.Kind switch
        {
            LengthKind.Zero => $"fs_read_string_zero({reader}, {encoding}, {strict})",
            LengthKind.Eof => $"fs_read_string({reader}, fs_reader_remaining({reader}), {encoding}, {strict})",
            _ => $"fs_read_string({reader}, {count}, {encoding}, {strict})",
        };
    }

    protected override string ReadBytes(BytesRef bytes, CodeWriter w, Context context)
    {
        var reader = context.Reader;
        if (bytes.Length.Kind == LengthKind.Eof) return $"fs_read_bytes({reader}, fs_reader_remaining({reader}))";
        return $"fs_read_bytes({reader}, {ReadCount(bytes.Length, w, context, 1, context.Field?.MaxItems)})";
    }

    protected override string ReadArray(ArrayRef array, CodeWriter w, Context context)
    {
        var elementType = Type(array.Element, false);
        var arrayType = Type(array);
        var reader = context.Reader;
        var result = Temp("array");
        var elementContext = context.Element();
        if (array.Length.Kind is LengthKind.Until or LengthKind.Eof)
        {
            // The length isn't known: the array grows.
            var items = Temp("items");
            var length = Temp("length");
            var capacity = Temp("capacity");
            w.Line($"{Declare(Pointer(elementType), items)} = NULL;");
            w.Line($"size_t {length} = 0;");
            w.Line($"size_t {capacity} = 0;");
            w.OpenInline(array.Length.Kind == LengthKind.Eof ? $"while (fs_reader_remaining({reader}) > 0 && !fs_reader_failed({reader}))" : $"while (!fs_reader_failed({reader}))");
            w.OpenInline($"if ({length} == {capacity})");
            w.Line($"{items} = ({Pointer(elementType)})fs_reader_grow({reader}, {items}, {length}, &{capacity}, sizeof({elementType}));");
            w.Line($"if ({items} == NULL) break;");
            w.Close();
            if (array.Length.Kind == LengthKind.Eof)
            {
                w.Line($"{items}[{length}++] = {Read(array.Element, w, elementContext)};");
            }
            else
            {
                var item = Temp("item");
                w.Line($"{Declare(elementType, item)} = {Read(array.Element, w, elementContext)};");
                w.Line($"{items}[{length}++] = {item};");
                w.Line($"if ({Condition(array.Length.Expression!, ElementContext(array, item))}) break;");
            }

            w.Close();
            w.Line($"{arrayType} {result} = {{ {items}, {items} != NULL ? {length} : 0 }};");
            return result;
        }

        var count = ReadCount(array.Length, w, context, MinSize(array.Element), context.Field?.MaxItems);
        var elements = Temp("items");
        w.Line($"{Declare(Pointer(elementType), elements)} = ({Pointer(elementType)})fs_reader_alloc_array({reader}, {count}, sizeof({elementType}));");
        w.Line($"{arrayType} {result} = {{ {elements}, {elements} != NULL ? {count} : 0 }};");
        var index = Temp("i");
        w.OpenInline($"for (size_t {index} = 0; {index} < {result}.length && !fs_reader_failed({reader}); {index}++)");
        w.Line($"{result}.items[{index}] = {Read(array.Element, w, elementContext)};");
        w.Close();
        return result;
    }

    protected override string ReadMap(MapRef map, CodeWriter w, Context context)
    {
        var keyType = Type(map.Key, false);
        var valueType = Type(map.Value, false);
        var mapType = Type(map);
        var reader = context.Reader;
        var count = ReadCount(map.Length, w, context, MinSize(map.Key), context.Field?.MaxItems);
        var result = Temp("map");
        var keys = Temp("keys");
        var values = Temp("values");
        w.Line($"{Declare(Pointer(keyType), keys)} = ({Pointer(keyType)})fs_reader_alloc_array({reader}, {count}, sizeof({keyType}));");
        w.Line($"{Declare(Pointer(valueType), values)} = ({Pointer(valueType)})fs_reader_alloc_array({reader}, {count}, sizeof({valueType}));");
        w.Line($"{mapType} {result} = {{ {keys}, {values}, {keys} != NULL && {values} != NULL ? {count} : 0 }};");
        var index = Temp("i");
        var entryContext = context.Element();
        w.OpenInline($"for (size_t {index} = 0; {index} < {result}.length && !fs_reader_failed({reader}); {index}++)");
        w.Line($"{result}.keys[{index}] = {Read(map.Key, w, entryContext)};");
        w.Line($"{result}.values[{index}] = {Read(map.Value, w, entryContext)};");
        w.Close();
        return result;
    }

    protected override string ReadOptional(OptionalRef optional, CodeWriter w, Context context)
    {
        var valueType = Type(optional.Inner);
        var result = Temp("optional");
        w.Line($"{Declare(Pointer(valueType), result)} = NULL;");
        w.OpenInline($"if (fs_read_bool({context.Reader}))");
        w.Line($"{result} = ({Pointer(valueType)})fs_reader_alloc({context.Reader}, sizeof({valueType}));");
        var value = Read(optional.Inner, w, context.Element());
        w.Line($"if ({result} != NULL) *{result} = {value};");
        w.Close();
        return result;
    }

    protected override string ReadSized(SizedRef sized, CodeWriter w, Context context)
    {
        var count = ReadCount(sized.Length, w, context, 1, null);
        var sub = Temp("reader");
        w.Line($"fs_reader {sub} = fs_reader_slice({context.Reader}, {count});");
        var value = Temp("value");
        w.Line($"{Declare(Type(sized.Inner), value)} = {{0}};");
        w.Line($"{value} = {Read(sized.Inner, w, context.WithReader("&" + sub))};");
        if (sized.Fill != null)
        {
            var pattern = Temp("fill");
            w.Line($"static const uint8_t {pattern}[] = {{ {FillBytes(sized)} }};");
            w.Line($"fs_reader_skip_fill(&{sub}, {pattern}, sizeof {pattern}, {(options.ValidateStrings && StrictFill(sized) ? "true" : "false")});");
        }

        w.Line($"fs_reader_end_slice({context.Reader}, &{sub});");
        return value;
    }

    protected override string ReadFixedPoint(FixedPointRef fixedPoint, CodeWriter w, Context context) =>
        $"((double){ReadPrimitive(fixedPoint.Base, w, context)} / {FloatLiteral(Math.Pow(2, fixedPoint.FractionBits))})";

    protected override string ReadEnum(NamedRef named, EnumDef enumDef, CodeWriter w, Context context)
    {
        var name = Use(enumDef, true);
        var enumValue = $"({name})fs_read_{Method(named.As ?? enumDef.Type).ToLowerInvariant()}({context.Reader})";
        if (!options.ValidateEnums || enumDef.AllowUnknown || enumDef.Flags) return enumValue;
        var checkedValue = Temp("enum");
        w.Line($"{name} {checkedValue} = {enumValue};");
        w.Line($"if (!{name}_is_defined({checkedValue})) fs_reader_failf({context.Reader}, \"Unknown {enumDef.Name} value %lld\", (long long){checkedValue});");
        return checkedValue;
    }

    protected override string ReadTaggedVariant(NamedRef named, VariantDef variant, CodeWriter w, Context context)
    {
        var name = Use(variant, true);
        var tag = Expression(named.Tag!, context, out _);
        return Project.TagKind(variant) == VariantTagKind.String
            ? $"{name}_read_case({context.Reader}, {name}_case_of({context.Reader}, {tag}))"
            : $"{name}_read_case({context.Reader}, ({TagType(variant)}){tag})";
    }

    protected override string ReadDefinition(TypeDef definition, CodeWriter w, Context context)
    {
        if (definition is VariantDef { Tag: null }) throw new CodegenException($"{definition.Name} needs its tag from the enclosing type");
        return $"{Use(definition, true)}_read({context.Reader})";
    }

    // ------------------------------------------------------------------ writing values

    protected override void WriteLengthPrefix(PrimitiveRef prefix, string count, CodeWriter w, Context context) =>
        w.Line($"fs_write_{Method(prefix).ToLowerInvariant()}({context.Writer}, ({PrimitiveType(prefix.Kind)}){count});");

    protected override void CheckFixedCount(string count, int length, string what, CodeWriter w, Context context) =>
        w.Line($"if ((size_t)({count}) != {length}) fs_writer_fail({context.Writer}, {CString($"{what} must have exactly {length} elements")});");

    private void WritePrimitiveValue(PrimitiveRef primitive, string value, CodeWriter w, Context context) =>
        w.Line($"fs_write_{Method(primitive).ToLowerInvariant()}({context.Writer}, {value});");

    protected override void WritePrimitive(PrimitiveRef primitive, string value, CodeWriter w, Context context) =>
        WritePrimitiveValue(primitive, value, w, context);

    private string ByteCount(StringRef str, string value) => $"fs_string_byte_length({value}, {WireEncoding(str)})";

    protected override void WriteString(StringRef str, string value, CodeWriter w, Context context)
    {
        var encoding = WireEncoding(str);
        if (str.Max is { } max)
            w.Line($"if (fs_string_utf16_length({value}) > {max}) fs_writer_fail({context.Writer}, {CString($"{What(context)} has more than {max} characters")});");
        if (str.Padding != StringPadding.None)
        {
            WritePadded(str, value, w, context);
            return;
        }

        if (str.Length.Kind == LengthKind.Zero)
        {
            w.Line($"fs_write_string_zero({context.Writer}, {value}, {encoding});");
            return;
        }

        if (str.Length.Kind is LengthKind.Default or LengthKind.Prefix or LengthKind.Fixed)
            WriteCount(str.Length, ByteCount(str, value), w, context, What(context));
        w.Line($"fs_write_string({context.Writer}, {value}, {encoding});");
    }

    private void WritePadded(StringRef str, string value, CodeWriter w, Context context)
    {
        var encoding = WireEncoding(str);
        var text = Temp("text");
        var size = Temp("size");
        var writer = context.Writer;
        w.Line($"fs_string {text} = {value};");
        w.Line($"size_t {size} = (size_t)({PaddedSize(str.Length, context)});");
        w.Line($"if ({ByteCount(str, text)} > {size}) fs_writer_failf({writer}, \"{What(context)} must take at most %zu bytes\", {size});");
        if (str.Padding == StringPadding.Terminated)
            w.Line($"if ({text}.length > 0 && memchr({text}.data, 0, {text}.length) != NULL) fs_writer_fail({writer}, {CString($"{What(context)} must not contain NUL")});");
        if (str.Padding == StringPadding.Padded && options.ValidateStrings && StrictPadding(str))
            w.Line($"if ({text}.length > 0 && (uint8_t){text}.data[{text}.length - 1] == {PadByte(str)}) fs_writer_fail({writer}, {CString($"{What(context)} must not end with its pad character")});");
        w.Line($"fs_write_string_padded({writer}, {text}, {size}, {PadByte(str)}, {encoding});");
    }

    protected override void WriteBytes(BytesRef bytes, string value, CodeWriter w, Context context)
    {
        var temp = Temp("bytes");
        w.Line($"fs_bytes {temp} = {value};");
        WriteCount(bytes.Length, $"{temp}.length", w, context, What(context));
        w.Line($"fs_write_bytes({context.Writer}, {temp}.data, {temp}.length);");
    }

    protected override void WriteArray(ArrayRef array, string value, CodeWriter w, Context context)
    {
        var items = Temp("items");
        w.Line($"{Type(array)} {items} = {value};");
        WriteCount(array.Length, $"{items}.length", w, context, What(context));
        var index = Temp("i");
        w.OpenInline($"for (size_t {index} = 0; {index} < {items}.length; {index}++)");
        Write(array.Element, $"{items}.items[{index}]", w, context.Element());
        w.Close();
    }

    protected override void WriteMap(MapRef map, string value, CodeWriter w, Context context)
    {
        var entries = Temp("entries");
        w.Line($"{Type(map)} {entries} = {value};");
        WriteCount(map.Length, $"{entries}.length", w, context, What(context));
        var index = Temp("i");
        var entryContext = context.Element();
        w.OpenInline($"for (size_t {index} = 0; {index} < {entries}.length; {index}++)");
        Write(map.Key, $"{entries}.keys[{index}]", w, entryContext);
        Write(map.Value, $"{entries}.values[{index}]", w, entryContext);
        w.Close();
    }

    protected override void WriteOptional(OptionalRef optional, string value, CodeWriter w, Context context)
    {
        var temp = Temp("optional");
        w.Line($"{Declare(Type(optional), temp)} = {value};");
        w.Line($"fs_write_bool({context.Writer}, {temp} != NULL);");
        w.OpenInline($"if ({temp} != NULL)");
        Write(optional.Inner, $"(*{temp})", w, context.Element());
        w.Close();
    }

    protected override void WriteSized(SizedRef sized, string value, CodeWriter w, Context context)
    {
        var sub = Temp("writer");
        var writer = context.Writer;
        w.Line($"fs_writer {sub};");
        w.Line($"fs_writer_init(&{sub});");
        Write(sized.Inner, value, w, context.WithWriter("&" + sub));
        var length = $"{sub}.size";
        if (sized.Fill == null)
        {
            WriteCount(sized.Length, length, w, context, What(context));
            w.Line($"fs_write_bytes({writer}, {sub}.data, {sub}.size);");
        }
        else
        {
            var size = Temp("size");
            w.Line($"size_t {size} = (size_t)({PaddedSize(sized.Length, context)});");
            w.Line($"if ({length} > {size}) fs_writer_failf({writer}, \"{What(context)} must take at most %zu bytes\", {size});");
            w.Line($"fs_write_bytes({writer}, {sub}.data, {sub}.size);");
            var pattern = Temp("fill");
            w.Line($"static const uint8_t {pattern}[] = {{ {FillBytes(sized)} }};");
            w.Line($"if ({size} > {length}) fs_write_fill({writer}, {pattern}, sizeof {pattern}, {size} - {length});");
        }

        w.Line($"fs_writer_merge({writer}, &{sub});");
        w.Line($"fs_writer_free(&{sub});");
    }

    protected override void WriteFixedPoint(FixedPointRef fixedPoint, string value, CodeWriter w, Context context) =>
        WritePrimitiveValue(fixedPoint.Base, $"({PrimitiveType(fixedPoint.Base.Kind)})fs_round_even({value} * {FloatLiteral(Math.Pow(2, fixedPoint.FractionBits))})", w, context);

    protected override void WriteEnum(NamedRef named, EnumDef enumDef, string value, CodeWriter w, Context context)
    {
        Use(enumDef, true);
        var wire = named.As ?? enumDef.Type;
        WritePrimitiveValue(wire, $"({PrimitiveType(wire.Kind)}){value}", w, context);
    }

    protected override void WriteTaggedVariant(NamedRef named, VariantDef variant, string value, CodeWriter w, Context context) =>
        w.Line($"{Use(variant, true)}_write_content({context.Writer}, &({value}));");

    protected override void WriteDefinition(TypeDef definition, string value, CodeWriter w, Context context) =>
        w.Line($"{Use(definition, true)}_write({context.Writer}, &({value}));");

    // ------------------------------------------------------------------ variants

    /// <summary>The type of a variant's tag: the enum it is a member of, or a type of its own.</summary>
    private string TagType(VariantDef variant) => TagEnum(variant) is { } tagEnum ? Use(tagEnum, true) : $"{CName(variant)}_case";

    private string CaseValue(VariantDef variant, VariantCase variantCase)
    {
        if (TagEnum(variant) is { } enumDef)
        {
            return variantCase.TagMember != null
                ? $"{CName(enumDef)}_{variantCase.TagMember}"
                : $"(({CName(enumDef)}){IntLiteral(variantCase.TagValue ?? 0)})";
        }

        return $"{CName(variant)}_case_{variantCase.Name}";
    }

    private string CaseType(VariantCase variantCase) =>
        IsBoxed(variantCase.Type!) ? Pointer(Type(variantCase.Type!, false)) : Type(variantCase.Type!);

    protected override string Variant(VariantDef variant)
    {
        var name = CName(variant);
        var stringTags = Project.TagKind(variant) == VariantTagKind.String;
        var resolvedTag = variant.Tag != null ? Unalias(variant.Tag) : null;
        var ownTag = TagEnum(variant) == null;
        BeginFile();
        var h = new CodeWriter();
        Doc(h, variant.Doc, variant.Tag != null ? $"Tag: {Describe(variant.Tag)}." : "The tag is stored outside (see the fields using it).");
        if (ownTag)
        {
            // String tags are mapped to the case index; case_of and tag_of convert.
            var underlying = stringTags ? "int32_t" : resolvedTag is PrimitiveRef primitive ? PrimitiveType(primitive.Kind) : "int64_t";
            h.Line($"typedef {underlying} {name}_case;");
            for (var i = 0; i < variant.Cases.Count; i++)
            {
                var variantCase = variant.Cases[i];
                h.Line($"#define {name}_case_{variantCase.Name} (({name}_case){IntLiteral(stringTags ? i : variantCase.TagValue ?? 0)})");
            }

            h.Line();
        }

        var tagType = TagType(variant);
        h.OpenInline($"struct {name}");
        h.Line("/** The active case. */");
        h.Line($"{tagType} kind;");
        var typed = variant.Cases.Where(c => c.Type != null).ToList();
        if (typed.Count > 0)
        {
            h.OpenInline("union");
            foreach (var variantCase in typed)
            {
                Doc(h, variantCase.Doc ?? $"The value of case {variantCase.Name}; only meaningful when kind is {variantCase.Name}.", $"Wire: {Describe(variantCase.Type!)}.");
                h.Line($"{Declare(CaseType(variantCase), CaseMember(variantCase.Name))};");
            }

            h.Close(";");
        }

        h.Close(";");
        h.Line();
        if (stringTags)
        {
            h.Line("/** The case of a tag; fails the reader for an unknown one. */");
            h.Line($"{name}_case {name}_case_of(fs_reader *reader, fs_string tag);");
            h.Line("/** The tag of a case. */");
            h.Line($"fs_string {name}_tag_of({name}_case kind);");
        }

        if (variant.Tag != null) h.Line($"{name} {name}_read(fs_reader *reader);");
        h.Line($"/** Reads the content of a case, whose tag is known. */");
        h.Line($"{name} {name}_read_case(fs_reader *reader, {tagType} kind);");
        h.Line($"void {name}_write(fs_writer *writer, const {name} *value);");
        h.Line($"/** Writes the content of the active case, without its tag. */");
        h.Line($"void {name}_write_content(fs_writer *writer, const {name} *value);");
        var header = _usage;

        BeginFile();
        var c = new CodeWriter();
        if (stringTags)
        {
            c.OpenInline($"{name}_case {name}_case_of(fs_reader *reader, fs_string tag)");
            foreach (var variantCase in variant.Cases)
                c.Line($"if (fs_string_eq(tag, {StringLiteral(variantCase.TagMember!)})) return {name}_case_{variantCase.Name};");
            c.Line($"fs_reader_failf(reader, \"Unknown {variant.Name} tag '%.*s'\", (int)tag.length, tag.data);");
            c.Line($"return ({name}_case)0;");
            c.Close();
            c.Line();
            c.OpenInline($"fs_string {name}_tag_of({name}_case kind)");
            c.OpenInline("switch (kind)");
            foreach (var variantCase in variant.Cases)
            {
                c.Line($"case {name}_case_{variantCase.Name}:");
                c.Line($"    return {StringLiteral(variantCase.TagMember!)};");
            }

            c.Line("default:");
            c.Line("    return FS_STR(\"\");");
            c.Close();
            c.Close();
            c.Line();
        }

        if (variant.Tag != null)
        {
            c.OpenInline($"{name} {name}_read(fs_reader *reader)");
            if (TagEnum(variant) is { } tagEnum)
                c.Line($"return {name}_read_case(reader, ({tagType})fs_read_{Method(((NamedRef)variant.Tag).As ?? tagEnum.Type).ToLowerInvariant()}(reader));");
            else if (stringTags)
                c.Line($"return {name}_read_case(reader, {name}_case_of(reader, {Read(variant.Tag, c, Context.Empty)}));");
            else if (resolvedTag is PrimitiveRef tagPrimitive)
                c.Line($"return {name}_read_case(reader, ({tagType})fs_read_{Method(tagPrimitive).ToLowerInvariant()}(reader));");
            else
                throw new CodegenException($"The tag of {variant.Name} must be a number, an enum or a string");
            c.Close();
            c.Line();
        }

        c.OpenInline($"{name} {name}_read_case(fs_reader *reader, {tagType} kind)");
        c.Line($"{name} result = {{0}};");
        c.Line("result.kind = kind;");
        c.OpenInline("switch (kind)");
        foreach (var variantCase in variant.Cases)
        {
            c.OpenInline($"case {CaseValue(variant, variantCase)}:");
            if (variantCase.Type != null)
            {
                var member = $"result.{CaseMember(variantCase.Name)}";
                var target = member;
                if (IsBoxed(variantCase.Type))
                {
                    target = $"(*{member})";
                    _pointerTargets[target] = (member, Type(variantCase.Type));
                }

                Assign(target, Read(variantCase.Type, c, Context.Empty), c);
            }

            c.Line("break;");
            c.Close();
        }

        c.Line("default:");
        c.Line($"    fs_reader_failf(reader, \"Unknown {variant.Name} tag %lld\", (long long)kind);");
        c.Line("    break;");
        c.Close();
        c.Line("return result;");
        c.Close();
        c.Line();

        c.OpenInline($"void {name}_write(fs_writer *writer, const {name} *value)");
        if (TagEnum(variant) != null || resolvedTag is PrimitiveRef)
        {
            var wire = TagWire(variant)!;
            c.Line($"fs_write_{Method(wire).ToLowerInvariant()}(writer, ({PrimitiveType(wire.Kind)})value->kind);");
        }
        else if (variant.Tag != null && stringTags)
        {
            Write(variant.Tag, $"{name}_tag_of(value->kind)", c, Context.Empty);
        }

        c.Line($"{name}_write_content(writer, value);");
        c.Close();
        c.Line();

        c.OpenInline($"void {name}_write_content(fs_writer *writer, const {name} *value)");
        c.OpenInline("switch (value->kind)");
        foreach (var variantCase in variant.Cases)
        {
            c.OpenInline($"case {CaseValue(variant, variantCase)}:");
            if (variantCase.Type != null)
            {
                var member = $"value->{CaseMember(variantCase.Name)}";
                Write(variantCase.Type, IsBoxed(variantCase.Type) ? $"(*{member})" : member, c, Context.Empty);
            }

            c.Line("break;");
            c.Close();
        }

        c.Line("default:");
        c.Line($"    fs_writer_failf(writer, \"Unknown {variant.Name} tag %lld\", (long long)value->kind);");
        c.Line("    break;");
        c.Close();
        c.Close();
        QueueSource(variant, header, _usage, c);
        return HeaderFile(variant, header, h);
    }

    // ------------------------------------------------------------------ registry

    /// <summary>
    /// The registry: a header with a visitor (a callback per packet), <c>dispatch</c>, <c>name_of</c> and the ids, and its
    /// source file. With protocols each has a set of its own (<c>Packets_LoginServerbound_dispatch</c>).
    /// </summary>
    private void Registry()
    {
        var registries = Registries(RegistryName);
        foreach (var registry in registries)
        {
            foreach (var packet in registry.Packets.Where(p => p.Params.Count > 0))
                Output.Diagnostics.Warning($"{packet.Name} has parameters and is left out of the packet registry", packet.Source);
        }

        BeginFile();
        var header = new StringBuilder(Preamble());
        header.Append($"#ifndef FS_GEN_{RegistryName}_H\n#define FS_GEN_{RegistryName}_H\n\n#include \"{RuntimeHeader}\"\n");
        var packets = registries.SelectMany(r => r.Packets).Where(p => p.Params.Count == 0).DistinctBy(p => p.QualifiedName)
            .OrderBy(p => CName(p), StringComparer.Ordinal).ToList();
        foreach (var packet in packets) header.Append($"#include \"{HeaderName(packet)}\"\n");
        header.Append('\n');

        var source = new StringBuilder(Preamble());
        source.Append($"#include \"{RegistryName}.h\"\n\n");
        foreach (var (protocol, list) in registries)
        {
            var members = list.Where(p => p.Params.Count == 0).ToList();
            var prefix = protocol == null ? RegistryName : $"{RegistryName}_{protocol.Name}";
            if (protocol != null) header.Append($"/* {Escape(protocol.Doc ?? $"Packet id dispatch for protocol {protocol.Name}.")} {Escape(ProtocolRemark(protocol, members.Count))} */\n");
            RegistryMembers(header, source, prefix, members);
        }

        header.Append("#endif\n");
        Output.Files.Add(new GeneratedFile($"{RegistryName}.h", header.ToString()));
        Output.Files.Add(new GeneratedFile($"{RegistryName}.c", source.ToString()));
    }

    private void RegistryMembers(StringBuilder header, StringBuilder source, string prefix, List<StructDef> packets)
    {
        var text = IsTextRegistry(packets);
        var idType = text ? "const char *" : "uint32_t";
        string Key(StructDef packet) => text ? CString(packet.TextId!) : $"{packet.Id!.Value.ToString(CultureInfo.InvariantCulture)}u";

        header.Append($"/** Calls X(Type, id) for every packet, in the order of the ids. */\n#define {prefix}_FOR_EACH(X)");
        foreach (var packet in packets) header.Append($" \\\n    X({CName(packet)}, {Key(packet)})");
        header.Append("\n\n");

        header.Append($"/** What dispatch calls for the packets it reads; a callback that is NULL ignores its packet. */\ntypedef struct {prefix}_visitor\n{{\n    void *context;\n");
        foreach (var packet in packets) header.Append($"    void (*visit_{CName(packet)})(void *context, {CName(packet)} *packet);\n");
        header.Append($"}} {prefix}_visitor;\n\n");
        header.Append($"/** Reads the packet with the id and passes it to the visitor. Returns false for unknown ids; whether the packet was read is the reader's. */\n");
        header.Append($"bool {prefix}_dispatch({idType} id, fs_reader *reader, const {prefix}_visitor *visitor);\n");
        header.Append($"/** The packet name for an id, or NULL. */\nconst char *{prefix}_name_of({idType} id);\n");
        header.Append($"/** All packet ids. */\nextern const {(text ? "char *const" : "uint32_t")} {prefix}_ids[];\nextern const size_t {prefix}_id_count;\n\n");

        source.Append($"bool {prefix}_dispatch({idType} id, fs_reader *reader, const {prefix}_visitor *visitor)\n{{\n");
        if (text)
        {
            foreach (var packet in packets)
            {
                var type = CName(packet);
                source.Append($"    if (strcmp(id, {Key(packet)}) == 0)\n    {{\n        {type} packet = {type}_read(reader);\n");
                source.Append($"        if (!fs_reader_failed(reader) && visitor->visit_{type} != NULL) visitor->visit_{type}(visitor->context, &packet);\n        return true;\n    }}\n");
            }

            source.Append("    return false;\n}\n\n");
            source.Append($"const char *{prefix}_name_of(const char *id)\n{{\n");
            foreach (var packet in packets) source.Append($"    if (strcmp(id, {Key(packet)}) == 0) return \"{packet.Name}\";\n");
            source.Append("    return NULL;\n}\n\n");
        }
        else
        {
            source.Append("    switch (id)\n    {\n");
            foreach (var packet in packets)
            {
                var type = CName(packet);
                source.Append($"    case {Key(packet)}:\n    {{\n        {type} packet = {type}_read(reader);\n");
                source.Append($"        if (!fs_reader_failed(reader) && visitor->visit_{type} != NULL) visitor->visit_{type}(visitor->context, &packet);\n        return true;\n    }}\n");
            }

            source.Append("    default:\n        return false;\n    }\n}\n\n");
            source.Append($"const char *{prefix}_name_of(uint32_t id)\n{{\n    switch (id)\n    {{\n");
            foreach (var packet in packets) source.Append($"    case {Key(packet)}:\n        return \"{packet.Name}\";\n");
            source.Append("    default:\n        return NULL;\n    }\n}\n\n");
        }

        // An array of no elements isn't C.
        source.Append($"const {(text ? "char *const" : "uint32_t")} {prefix}_ids[] = {{ {(packets.Count == 0 ? (text ? "NULL" : "0u") : string.Join(", ", packets.Select(Key)))} }};\n");
        source.Append($"const size_t {prefix}_id_count = {packets.Count};\n\n");
    }
}
