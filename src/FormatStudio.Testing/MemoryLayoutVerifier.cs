using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FormatStudio.Codegen;
using FormatStudio.Codegen.Memory;
using FormatStudio.Model;
using FormatStudio.Projects;
using FormatStudio.Simulation;

namespace FormatStudio.Testing;

/// <summary>
/// Checks the output of the memory generators: the Java accessors against the simulator, and the offsets GLSL gives the
/// generated structs against the layouts. Problems are returned or thrown as <see cref="GeneratedCodeException"/>.
/// </summary>
public static class MemoryLayoutVerifier
{
    private const int Start = 3;

    private static GeneratedOutput Generate(FormatProject project, CodegenTarget target, string generator)
    {
        if (target.Generator != generator) throw new ArgumentException($"{target.Generator} isn't {generator}", nameof(target));
        var output = CodeGeneration.Generate(project, target);
        if (output.Diagnostics.HasErrors) throw new GeneratedCodeException(string.Join("\n", output.Diagnostics));
        return output;
    }

    private static IEnumerable<StructDef> Structs(FormatProject project, CodegenTarget target) => project.Types.Values
        .OfType<StructDef>()
        .Where(s => !CodeGeneration.Excluded(project, target).Contains(s.QualifiedName))
        .OrderBy(s => s.Name, StringComparer.Ordinal);

    // ------------------------------------------------------------------ Java

    /// <summary>
    /// Encodes <paramref name="iterations"/> random values of every struct with the simulator. The generated accessors
    /// must read the simulator's values out of its bytes, and give the same bytes when they write those values into empty
    /// memory, one value at a time and with the bulk copies. Returns one message per failure.
    /// </summary>
    public static IReadOnlyList<string> CheckJavaAgainstSimulator(FormatProject project, CodegenTarget target, JavaToolchain java, int iterations)
    {
        var output = Generate(project, target, JavaMemoryGenerator.GeneratorName);
        var options = new OptionReader(target.Options, project.Generators.Get(target.Generator).Options);
        var harness = new JavaHarnessWriter(options.Text("package"), options.Choice("unsigned") == "widen");
        var layouts = new MemoryLayouts(project);
        var codec = new Codec(project);
        var failures = new List<string>();
        foreach (var structDef in Structs(project, target))
        {
            for (var i = 0; i < iterations; i++)
            {
                var type = new NamedRef(structDef.Name);
                var random = new RandomValues(project, Simulator.FuzzSeed(1, structDef.Name, i)).Generate(type);
                var encoded = codec.Encode(type, random);
                if (!encoded.Success)
                {
                    failures.Add($"{structDef.Name}: the simulator can't encode a random value: {string.Join("; ", encoded.Diagnostics)}");
                    continue;
                }

                harness.Add(layouts.Of(structDef), (JsonObject)codec.Decode(type, encoded.Bytes).Value!, encoded.Bytes);
            }
        }

        var directory = Path.Combine(Path.GetTempPath(), "format-studio-memory-" + Guid.NewGuid().ToString("N"));
        try
        {
            var classes = java.Compile(output, harness.Source(), directory, release: 22);
            var lines = java.Run(classes, "Harness", "").Split('\n', StringSplitOptions.RemoveEmptyEntries);
            if (lines.LastOrDefault() != "done") throw new GeneratedCodeException("The harness didn't finish:\n" + string.Join("\n", lines));
            failures.AddRange(lines[..^1]);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }

        return failures;
    }

    private sealed class JavaHarnessWriter(string package, bool widen)
    {
        private readonly StringBuilder _jobs = new();
        private int _count;
        private int _temp;

        private string Class(string name) => $"{package}.{name}";

        public void Add(MemoryStruct layout, JsonObject value, byte[] bytes)
        {
            var name = Class(layout.Definition.Name);
            var body = new CodeWriter();
            body.Indent();
            body.OpenInline($"static void job{_count++}()");
            body.Line($"byte[] expected = bytes(\"{System.Convert.ToHexString(bytes)}\");");
            body.Line($"MemorySegment read = shifted(expected);");
            body.Line($"byte[] single = new byte[expected.length + {Start}];");
            body.Line($"byte[] bulk = new byte[expected.length + {Start}];");
            body.Line("MemorySegment written = MemorySegment.ofArray(single);");
            body.Line("MemorySegment copied = MemorySegment.ofArray(bulk);");
            if (HasConstants(layout)) body.Line($"{name}.writeConstants(written, {Start}L);");
            Struct(body, layout, value, $"{Start}L", layout.Definition.Name);
            body.Line($"compare(\"{layout.Definition.Name}\", expected, single);");
            body.Close();
            _jobs.Append(body).Append('\n');
        }

        private static bool HasConstants(MemoryStruct layout) => layout.Fields.Any(f =>
            f.Definition.Const != null || MemoryLayouts.Flatten(f.Type).Leaf is NestedType nested && HasConstants(nested.Struct));

        private void Struct(CodeWriter w, MemoryStruct layout, JsonObject value, string at, string path)
        {
            var name = Class(layout.Definition.Name);
            foreach (var field in layout.Fields)
            {
                var method = JavaMemoryEmitter.Method(field.Definition);
                var item = value[field.Definition.Name];
                var (leaf, lengths) = MemoryLayouts.Flatten(field.Type);
                var leaves = new List<JsonNode?>();
                Value(w, name, method, field.Type, item, at, [], $"{path}.{field.Definition.Name}", field.Definition.Const != null, leaves);
                if (lengths.Count > 0) Bulk(w, name, method, leaf, leaves, at, field.Offset, field.Type.Size, "", $"{path}.{field.Definition.Name}");
            }

            if (layout.Tail is not { } tail) return;
            var tailMethod = JavaMemoryEmitter.Method(tail.Definition);
            var items = Items(value[tail.Definition.Name], tail.Element);
            var tailPath = $"{path}.{tail.Definition.Name}";
            w.Line($"check({name}.sizeOf({items.Count}) == {layout.Size + items.Count * tail.Element.Size}L, \"{tailPath}: sizeOf\");");
            var values = new List<JsonNode?>();
            for (var i = 0; i < items.Count; i++)
                Value(w, name, tailMethod, tail.Element, items[i], at, [i], $"{tailPath}[{i}]", false, values, inTail: true);
            Bulk(w, name, tailMethod, MemoryLayouts.Flatten(tail.Element).Leaf, values, at, layout.Size, items.Count * tail.Element.Size,
                $", {items.Count}", tailPath);
        }

        /// <summary>The elements of an array value; byte arrays are hex strings.</summary>
        private static IReadOnlyList<JsonNode?> Items(JsonNode? value, MemoryType element)
        {
            if (value is JsonArray array) return array.ToList();
            var bytes = System.Convert.FromHexString(value!.GetValue<string>().Replace(" ", ""));
            return bytes.Select(b => (JsonNode?)JsonValue.Create((int)b)).ToList();
        }

        private void Value(CodeWriter w, string owner, string method, MemoryType type, JsonNode? value, string at, List<int> indices,
            string path, bool constant, List<JsonNode?> leaves, bool inTail = false)
        {
            var arguments = string.Concat(indices.Select(i => ", " + i.ToString(CultureInfo.InvariantCulture)));
            switch (type)
            {
                case FixedArrayType array:
                    var items = Items(value, array.Element);
                    if (items.Count != array.Count) throw new GeneratedCodeException($"{path}: the simulator gave {items.Count} elements");
                    for (var i = 0; i < items.Count; i++)
                        Value(w, owner, method, array.Element, items[i], at, [.. indices, i], $"{path}[{i}]", constant, leaves, inTail);
                    break;
                case NestedType nested:
                    var offset = "at" + _temp++;
                    w.Line($"long {offset} = {owner}.{method}({at}{arguments});");
                    // The writeConstants of the outer struct doesn't reach into its runtime array.
                    if (inTail && HasConstants(nested.Struct)) w.Line($"{Class(nested.Struct.Definition.Name)}.writeConstants(written, {offset});");
                    Struct(w, nested.Struct, (JsonObject)value!, offset, path);
                    break;
                case ScalarType scalar:
                    leaves.Add(value);
                    var literal = Literal(scalar, value);
                    w.Line($"check({Equal(scalar, $"{owner}.{method}(read, {at}{arguments})", literal)}, \"{path}: read\");");
                    if (!constant) w.Line($"{owner}.{method}(written, {at}{arguments}, {literal});");
                    break;
            }
        }

        private void Bulk(CodeWriter w, string owner, string method, MemoryType leaf, List<JsonNode?> leaves, string at, long offset, long size,
            string count, string path)
        {
            if (leaf is not ScalarType { Kind: not PrimitiveKind.Bool } scalar || scalar.Enum is { Flags: false, AllowUnknown: false }) return;
            var type = scalar.Kind switch
            {
                PrimitiveKind.F16 or PrimitiveKind.F32 => "float",
                PrimitiveKind.F64 => "double",
                PrimitiveKind.U8 or PrimitiveKind.I8 => "byte",
                PrimitiveKind.U16 or PrimitiveKind.I16 => "short",
                PrimitiveKind.U32 or PrimitiveKind.I32 => "int",
                _ => "long",
            };
            var values = "values" + _temp++;
            var name = char.ToUpperInvariant(method[0]) + method[1..];
            w.Line($"{type}[] {values} = new {type}[{leaves.Count + 1}];");
            w.Line($"{owner}.read{name}(read, {at}, {values}, 1{count});");
            for (var i = 0; i < leaves.Count; i++)
            {
                // The bulk copies carry the bits: unsigned values are the signed ones of the same size.
                var raw = scalar with { Enum = null };
                w.Line($"check({Equal(raw, $"{values}[{i + 1}]", Literal(raw, Number(scalar, leaves[i]), false))}, \"{path}[{i}]: bulk read\");");
            }

            w.Line($"{owner}.put{name}(copied, {at}, {values}, 1{count});");
            // Where this struct is, in the segment: nested structs know it only at run time.
            w.Line($"compareRange(\"{path}: bulk write\", expected, bulk, (int) ({at}) + {offset}, {size});");
        }

        private static JsonNode? Number(ScalarType type, JsonNode? value)
        {
            if (type.Enum is not { } enumDef || value is not JsonValue json || !json.TryGetValue<string>(out var text)) return value;
            long result = 0;
            foreach (var part in text.Split('|', StringSplitOptions.TrimEntries))
                result |= enumDef.FindByName(part)?.Value ?? long.Parse(part, CultureInfo.InvariantCulture);
            return JsonValue.Create(result);
        }

        private static double Float(JsonNode? value) => value!.GetValueKind() == JsonValueKind.String
            ? double.Parse(value.GetValue<string>(), CultureInfo.InvariantCulture)
            : double.Parse(value.ToJsonString(), CultureInfo.InvariantCulture);

        private string Literal(ScalarType type, JsonNode? value, bool widened = true)
        {
            if (type.Enum is { Flags: false, AllowUnknown: false } closed)
                return $"{Class(closed.Name)}.{JavaMemoryEmitter.Member(value!.GetValue<string>())}";
            switch (type.Kind)
            {
                case PrimitiveKind.Bool:
                    return value!.GetValue<bool>() ? "true" : "false";
                case PrimitiveKind.F16:
                    return $"Float.float16ToFloat((short) {BitConverter.HalfToUInt16Bits((Half)Float(value))})";
                case PrimitiveKind.F32:
                    return $"Float.intBitsToFloat(0x{BitConverter.SingleToUInt32Bits((float)Float(value)):x8})";
                case PrimitiveKind.F64:
                    return $"Double.longBitsToDouble(0x{BitConverter.DoubleToUInt64Bits(Float(value)):x16}L)";
            }

            var number = decimal.Parse(Number(type, value)!.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture);
            var bits = number > long.MaxValue ? unchecked((long)(ulong)number) : (long)number;
            var wide = widen && widened;
            return type.Kind switch
            {
                PrimitiveKind.U8 when wide => ((byte)bits).ToString(CultureInfo.InvariantCulture),
                PrimitiveKind.U16 when wide => ((ushort)bits).ToString(CultureInfo.InvariantCulture),
                PrimitiveKind.U32 when wide => ((uint)bits).ToString(CultureInfo.InvariantCulture) + "L",
                PrimitiveKind.U8 or PrimitiveKind.I8 => $"(byte) {unchecked((sbyte)bits)}",
                PrimitiveKind.U16 or PrimitiveKind.I16 => $"(short) {unchecked((short)bits)}",
                PrimitiveKind.U32 or PrimitiveKind.I32 => unchecked((int)bits).ToString(CultureInfo.InvariantCulture),
                _ => bits.ToString(CultureInfo.InvariantCulture) + "L",
            };
        }

        private static string Equal(ScalarType type, string actual, string expected)
        {
            if (type.Enum is { Flags: false, AllowUnknown: false }) return $"{actual} == {expected}";
            return type.Kind switch
            {
                PrimitiveKind.F16 => $"Float.floatToFloat16({actual}) == Float.floatToFloat16({expected})",
                PrimitiveKind.F32 => $"Float.floatToRawIntBits({actual}) == Float.floatToRawIntBits({expected})",
                PrimitiveKind.F64 => $"Double.doubleToRawLongBits({actual}) == Double.doubleToRawLongBits({expected})",
                _ => $"{actual} == {expected}",
            };
        }

        public string Source()
        {
            var main = new StringBuilder();
            for (var i = 0; i < _count; i++) main.Append(CultureInfo.InvariantCulture, $"        job{i}();\n");
            return $$"""
                import java.lang.foreign.MemorySegment;
                import java.util.Arrays;
                import java.util.HexFormat;

                public final class Harness {
                    public static void main(String[] args) {
                {{main}}        System.out.println("done");
                    }

                    static byte[] bytes(String hex) {
                        return HexFormat.of().parseHex(hex);
                    }

                    static MemorySegment shifted(byte[] bytes) {
                        byte[] result = new byte[bytes.length + {{Start}}];
                        System.arraycopy(bytes, 0, result, {{Start}}, bytes.length);
                        return MemorySegment.ofArray(result);
                    }

                    static void check(boolean passed, String what) {
                        if (!passed) System.out.println(what);
                    }

                    static void compare(String what, byte[] expected, byte[] shifted) {
                        byte[] actual = Arrays.copyOfRange(shifted, {{Start}}, shifted.length);
                        check(Arrays.equals(expected, actual), what + ": " + HexFormat.of().formatHex(expected) + " was written as "
                            + HexFormat.of().formatHex(actual));
                    }

                    static void compareRange(String what, byte[] expected, byte[] shifted, int from, long length) {
                        int start = from - {{Start}};
                        check(Arrays.equals(expected, start, start + (int) length, shifted, from, from + (int) length), what);
                    }

                {{_jobs}}}

                """;
        }
    }

    // ------------------------------------------------------------------ GLSL

    /// <summary>
    /// Compiles a shader which declares a buffer of every generated struct, and compares the offsets and array strides
    /// the compiler gave them with the layouts. Returns one message per failure.
    /// </summary>
    public static IReadOnlyList<string> CheckGlsl(FormatProject project, CodegenTarget target, GlslToolchain glsl)
    {
        var output = Generate(project, target, GlslGenerator.GeneratorName);
        var layouts = new MemoryLayouts(project);
        var structs = Structs(project, target).Select(layouts.Of).ToList();
        var shader = new StringBuilder("#version 450\n").Append(output.Files.Single().Content).Append("layout(local_size_x = 1) in;\n");
        for (var i = 0; i < structs.Count; i++)
        {
            var name = structs[i].Definition.Name;
            var members = structs[i].Tail != null ? $"{name}_MEMBERS" : $"{name} values[2];";
            shader.Append(CultureInfo.InvariantCulture, $"layout(std430, set = 0, binding = {i}) buffer Block_{name} {{ {members} }} block_{name};\n");
        }

        shader.Append("void main() {}\n");
        var spirv = new SpirvLayouts(glsl.Compile(shader.ToString()));
        var failures = new List<string>();
        foreach (var layout in structs)
        {
            var name = layout.Definition.Name;
            var expected = layout.Fields.Select(f => (f.Offset, f.Type)).ToList();
            if (layout.Tail is { } tail) expected.Add((tail.Offset, new FixedArrayType(tail.Element, 0)));
            var found = spirv.Structs(layout.Tail != null ? "Block_" + name : name).ToList();
            if (found.Count == 0) failures.Add($"{name}: the compiled shader has no layout of it");
            foreach (var type in found)
            {
                var offsets = spirv.Offsets(type);
                if (!offsets.SequenceEqual(expected.Select(e => e.Offset)))
                {
                    failures.Add($"{name}: GLSL puts its members at {string.Join(", ", offsets)}, not {string.Join(", ", expected.Select(e => e.Offset))}");
                    continue;
                }

                var members = spirv.Members(type);
                for (var i = 0; i < members.Count; i++) CheckStrides(spirv, members[i], expected[i].Type, name, failures);
                foreach (var stride in spirv.StridesOfArraysOf(type).Where(stride => stride != layout.Size))
                    failures.Add($"{name}: GLSL strides arrays of it by {stride} bytes, not {layout.Size}");
            }
        }

        return failures;
    }

    private static void CheckStrides(SpirvLayouts spirv, uint type, MemoryType expected, string name, List<string> failures)
    {
        if (expected is not FixedArrayType array) return;
        if (spirv.Array(type) is not var (element, stride)) failures.Add($"{name}: a member isn't an array in GLSL");
        else if (stride != array.Element.Size) failures.Add($"{name}: an array stride is {stride} in GLSL, not {array.Element.Size}");
        else CheckStrides(spirv, element, array.Element, name, failures);
    }

    /// <summary>The layout decorations of a SPIR-V module.</summary>
    private sealed class SpirvLayouts
    {
        private readonly Dictionary<uint, string> _names = [];
        private readonly Dictionary<uint, uint[]> _structs = [];
        private readonly Dictionary<uint, uint> _arrays = [];
        private readonly Dictionary<uint, long> _strides = [];
        private readonly Dictionary<(uint Type, uint Member), long> _offsets = [];

        public SpirvLayouts(byte[] module)
        {
            var words = new uint[module.Length / 4];
            for (var i = 0; i < words.Length; i++) words[i] = BinaryPrimitives.ReadUInt32LittleEndian(module.AsSpan(i * 4));
            if (words.Length < 5 || words[0] != 0x07230203) throw new GeneratedCodeException("Not a SPIR-V module");
            for (var at = 5; at < words.Length;)
            {
                var length = (int)(words[at] >> 16);
                if (length == 0) throw new GeneratedCodeException("Broken SPIR-V module");
                var operands = words.AsSpan(at + 1, length - 1);
                switch (words[at] & 0xFFFF)
                {
                    case 5: // OpName
                        var text = new byte[(operands.Length - 1) * 4];
                        for (var i = 1; i < operands.Length; i++) BinaryPrimitives.WriteUInt32LittleEndian(text.AsSpan((i - 1) * 4), operands[i]);
                        _names[operands[0]] = Encoding.UTF8.GetString(text).TrimEnd('\0');
                        break;
                    case 28 or 29: // OpTypeArray, OpTypeRuntimeArray
                        _arrays[operands[0]] = operands[1];
                        break;
                    case 30: // OpTypeStruct
                        _structs[operands[0]] = operands[1..].ToArray();
                        break;
                    case 71 when operands[1] == 6: // OpDecorate ArrayStride
                        _strides[operands[0]] = operands[2];
                        break;
                    case 72 when operands[2] == 35: // OpMemberDecorate Offset
                        _offsets[(operands[0], operands[1])] = operands[3];
                        break;
                }

                at += length;
            }
        }

        /// <summary>The struct types of a name which have a layout.</summary>
        public IEnumerable<uint> Structs(string name) =>
            _structs.Keys.Where(t => _names.GetValueOrDefault(t) == name && _offsets.ContainsKey((t, 0)));

        public IReadOnlyList<uint> Members(uint type) => _structs[type];

        public IReadOnlyList<long> Offsets(uint type) =>
            Enumerable.Range(0, _structs[type].Length).Select(i => _offsets.GetValueOrDefault((type, (uint)i), -1)).ToList();

        public (uint Element, long Stride)? Array(uint type) =>
            _arrays.TryGetValue(type, out var element) && _strides.TryGetValue(type, out var stride) ? (element, stride) : null;

        public IEnumerable<long> StridesOfArraysOf(uint element) =>
            _arrays.Where(a => a.Value == element && _strides.ContainsKey(a.Key)).Select(a => _strides[a.Key]);
    }
}
