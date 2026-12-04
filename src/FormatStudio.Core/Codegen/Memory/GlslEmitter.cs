using System.Globalization;
using System.Text;
using FormatStudio.Codegen.Java;
using FormatStudio.Model;
using FormatStudio.Projects;

namespace FormatStudio.Codegen.Memory;

internal sealed class GlslEmitter(FormatProject project, IReadOnlySet<string> skipped, string fileName) : MemoryEmitter(project, skipped)
{
    /// <summary>Keywords, reserved words and built-in type names of GLSL, which fields can't be named.</summary>
    private static readonly HashSet<string> Reserved = new(
        ("active asm atomic_uint attribute bool break buffer bvec2 bvec3 bvec4 case cast centroid class coherent common const continue " +
         "default discard dmat2 dmat3 dmat4 do double dvec2 dvec3 dvec4 else enum extern external false filter fixed flat float " +
         "fvec2 fvec3 fvec4 goto half highp hvec2 hvec3 hvec4 if image1D image2D image3D in inline inout input int interface " +
         "invariant isampler2D isampler3D ivec2 ivec3 ivec4 layout long lowp mat2 mat3 mat4 mediump namespace noinline noperspective " +
         "out output partition patch precise precision public readonly resource restrict return sample sampler1D sampler2D " +
         "sampler3D samplerCube shared short sizeof smooth static struct subroutine superp switch template this true typedef " +
         "uint uniform union unsigned usampler2D usampler3D using uvec2 uvec3 uvec4 varying vec2 vec3 vec4 void volatile while " +
         "writeonly int8_t uint8_t int16_t uint16_t int64_t uint64_t float16_t main texture")
        .Split(' '), StringComparer.Ordinal);

    private readonly SortedSet<string> _extensions = new(StringComparer.Ordinal);
    private readonly List<string> _enums = [];
    private readonly Dictionary<string, (MemoryStruct Layout, string Code)> _structs = new(StringComparer.Ordinal);

    protected override string Generator => GlslGenerator.GeneratorName;

    private void Require(params string[] extensions)
    {
        foreach (var extension in extensions) _extensions.Add(extension);
    }

    private string TypeName(ScalarType type)
    {
        if (type.Kind == PrimitiveKind.Bool) throw new CodegenException("A bool is 4 bytes in GLSL: use u32");
        if (type.Endian == Endian.Big && type.Size > 1) throw new CodegenException("Shaders read memory in little endian byte order");
        const string arithmetic = "GL_EXT_shader_explicit_arithmetic_types_";
        switch (type.Kind)
        {
            case PrimitiveKind.U8 or PrimitiveKind.I8:
                Require(arithmetic + "int8", "GL_EXT_shader_8bit_storage");
                return type.Kind == PrimitiveKind.U8 ? "uint8_t" : "int8_t";
            case PrimitiveKind.U16 or PrimitiveKind.I16:
                Require(arithmetic + "int16", "GL_EXT_shader_16bit_storage");
                return type.Kind == PrimitiveKind.U16 ? "uint16_t" : "int16_t";
            case PrimitiveKind.F16:
                Require(arithmetic + "float16", "GL_EXT_shader_16bit_storage");
                return "float16_t";
            case PrimitiveKind.U64 or PrimitiveKind.I64:
                Require(arithmetic + "int64");
                return type.Kind == PrimitiveKind.U64 ? "uint64_t" : "int64_t";
            case PrimitiveKind.U32:
                return "uint";
            case PrimitiveKind.I32:
                return "int";
            case PrimitiveKind.F32:
                return "float";
            default:
                return "double";
        }
    }

    private static void CheckTypeName(string name)
    {
        if (Reserved.Contains(name) || name.StartsWith("gl_", StringComparison.Ordinal) || name.Contains("__", StringComparison.Ordinal))
            throw new CodegenException($"GLSL reserves the name {name}");
    }

    private string MemberName(StructDef definition, FieldDef field)
    {
        var name = field.Name;
        if (name.StartsWith("gl_", StringComparison.Ordinal) || name.Contains("__", StringComparison.Ordinal))
            throw new CodegenException($"GLSL reserves the name {name}");
        if (!Reserved.Contains(name)) return name;
        Output.Diagnostics.Warning($"{definition.QualifiedName}: GLSL reserves the name {name}, the member is {name}_", definition.Source);
        return name + "_";
    }

    private static void Comment(CodeWriter w, string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        foreach (var line in text.Replace("\r", "").Trim().Split('\n')) w.Line("// " + line.TrimEnd('\\'));
    }

    /// <summary>The declaration of a member, e.g. <c>float weights[3][4]</c>.</summary>
    private string Declaration(StructDef definition, FieldDef field, MemoryType type, bool runtime)
    {
        var (leaf, lengths) = MemoryLayouts.Flatten(type);
        var name = leaf is NestedType nested ? nested.Struct.Definition.Name : TypeName((ScalarType)leaf);
        var result = new StringBuilder(name).Append(' ').Append(MemberName(definition, field));
        if (runtime) result.Append("[]");
        foreach (var length in lengths) result.Append(CultureInfo.InvariantCulture, $"[{length}]");
        return result.ToString();
    }

    protected override void Struct(MemoryStruct layout)
    {
        var definition = layout.Definition;
        CheckTypeName(definition.Name);
        if (MemoryLayouts.Std430Problem(layout) is { } problem) throw new CodegenException(problem);
        var w = new CodeWriter();
        Comment(w, definition.Doc);
        var offsets = layout.Fields.Select(f => (f.Definition, f.Offset)).ToList();
        if (layout.Tail is { } tail)
        {
            // GLSL has no type with a runtime array, only blocks: the members go into the block of a shader.
            offsets.Add((tail.Definition, tail.Offset));
            w.Line($"#define {definition.Name}_MEMBERS \\");
            w.Indent();
            foreach (var field in layout.Fields) w.Line(Declaration(definition, field.Definition, field.Type, false) + "; \\");
            w.Line(Declaration(definition, tail.Definition, tail.Element, true) + ";");
            w.Outdent();
            w.Line($"const int {definition.Name}_HEADER_SIZE = {layout.Size};");
            w.Line($"const int {definition.Name}_STRIDE_{tail.Definition.Name} = {tail.Element.Size};");
        }
        else
        {
            w.OpenInline($"struct {definition.Name}");
            foreach (var field in layout.Fields)
            {
                Comment(w, field.Definition.Doc);
                if (MemoryLayouts.Flatten(field.Type).Leaf is ScalarType { Enum: { } held }) w.Line($"// Holds {held.Name}_* values.");
                w.Line(Declaration(definition, field.Definition, field.Type, false) + ";");
            }

            w.Close(";");
            w.Line($"const int {definition.Name}_SIZE = {layout.Size};");
        }

        foreach (var (field, offset) in offsets) w.Line($"const int {definition.Name}_OFFSET_{field.Name} = {offset};");
        _structs[definition.Name] = (layout, w.ToString());
    }

    protected override void Enum(EnumDef enumDef)
    {
        CheckTypeName(enumDef.Name);
        var invariant = CultureInfo.InvariantCulture;
        var wire = enumDef.Type.Kind;
        var type = !Primitives.IsVariable(wire) && Primitives.Bits(wire) == 64 ? Primitives.IsSigned(wire) ? "int64_t" : "uint64_t"
            : enumDef.Members.All(m => m.Value is >= 0 and <= uint.MaxValue) ? "uint"
            : enumDef.Members.All(m => m.Value is >= int.MinValue and <= int.MaxValue) ? "int" : "int64_t";
        if (type.EndsWith("64_t", StringComparison.Ordinal)) Require("GL_EXT_shader_explicit_arithmetic_types_int64");
        var w = new CodeWriter();
        Comment(w, enumDef.Doc);
        foreach (var member in enumDef.Members)
        {
            Comment(w, member.Doc);
            var literal = type switch
            {
                "uint" => member.Value.ToString(invariant) + "u",
                "int" => member.Value == int.MinValue ? "int(0x80000000u)" : member.Value.ToString(invariant),
                "uint64_t" => unchecked((ulong)member.Value).ToString(invariant) + "ul",
                _ => member.Value.ToString(invariant) + "l",
            };
            w.Line($"const {type} {enumDef.Name}_{member.Name} = {literal};");
        }

        _enums.Add(w.ToString());
    }

    protected override void Finish()
    {
        var guard = "FORMAT_STUDIO_" + new string(fileName.Select(c => char.IsAsciiLetterOrDigit(c) ? char.ToUpperInvariant(c) : '_').ToArray());
        while (guard.Contains("__", StringComparison.Ordinal)) guard = guard.Replace("__", "_");
        var text = new StringBuilder();
        text.Append(JavaGenerator.FileMarker).Append('\n');
        text.Append("// std430 layouts, written by format-studio. Do not edit. Put them right after #version.\n");
        text.Append("#ifndef ").Append(guard).Append("\n#define ").Append(guard).Append('\n');
        if (_extensions.Count > 0) text.Append('\n');
        foreach (var extension in _extensions) text.Append("#extension ").Append(extension).Append(" : require\n");
        foreach (var code in _enums) text.Append('\n').Append(code);

        // A struct has to be declared before the ones holding it.
        var written = new HashSet<string>(StringComparer.Ordinal);
        void Append(string name)
        {
            if (!_structs.TryGetValue(name, out var entry) || !written.Add(name)) return;
            var types = entry.Layout.Fields.Select(f => f.Type).Concat(entry.Layout.Tail is { } tail ? [tail.Element] : []);
            foreach (var type in types)
                if (MemoryLayouts.Flatten(type).Leaf is NestedType nested) Append(nested.Struct.Definition.Name);
            text.Append('\n').Append(entry.Code);
            Output.Fragments[name] = entry.Code;
        }

        foreach (var name in _structs.Keys.Order(StringComparer.Ordinal)) Append(name);
        text.Append("\n#endif\n");
        Output.Files.Add(new GeneratedFile(fileName, text.ToString()));
    }
}
