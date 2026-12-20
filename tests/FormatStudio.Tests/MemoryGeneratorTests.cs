using System.Text.Json.Nodes;
using FormatStudio.Codegen;
using FormatStudio.Model;
using FormatStudio.Projects;
using FormatStudio.Testing;

namespace FormatStudio.Tests;

/// <summary>
/// The memory generators (java-memory and glsl): fixed layouts, their errors, the generated Java against the simulator
/// (skipped without a JDK) and the offsets a GLSL compiler gives the generated structs (skipped without one: set
/// FORMAT_STUDIO_GLSLC, or put glslc or glslangValidator on the PATH).
/// </summary>
public class MemoryGeneratorTests
{
    private static FormatProject Project(string settings, params (string File, string Text)[] types)
    {
        var directory = TestPaths.NewTempDirectory();
        File.WriteAllText(Path.Combine(directory, "p.fstudio.yaml"), settings);
        Directory.CreateDirectory(Path.Combine(directory, "types"));
        foreach (var (file, text) in types) File.WriteAllText(Path.Combine(directory, "types", file), text);
        var project = FormatProject.Load(directory);
        Assert.False(project.Diagnostics.HasErrors, string.Join("\n", project.Diagnostics));
        return project;
    }

    private static FormatProject Little(params (string File, string Text)[] types) =>
        Project("name: p\ndefaults:\n  endian: little\nsources: [types/*.yaml]\n", types);

    private static CodegenTarget Target(string generator, JsonObject? options = null) =>
        new() { Name = generator, Generator = generator, Output = "generated", Options = options ?? [] };

    private static CodegenTarget Java(string unsigned = "widen") =>
        Target("java-memory", new JsonObject { ["package"] = "generated.memory", ["unsigned"] = unsigned });

    private static GeneratedOutput Generated(FormatProject project, CodegenTarget target)
    {
        var output = CodeGeneration.Generate(project, target);
        Assert.False(output.Diagnostics.HasErrors, string.Join("\n", output.Diagnostics));
        return output;
    }

    private static string Errors(FormatProject project, CodegenTarget target) =>
        string.Join("\n", CodeGeneration.Generate(project, target).Diagnostics.Where(d => d.Severity == Severity.Error));

    /// <summary>The JDK, skipping the test when there is none or it is older than <paramref name="minimum"/>.</summary>
    private static JavaToolchain Jdk(int minimum = 22)
    {
        var java = JavaToolchain.Find();
        if (java == null) Assert.Skip(JavaToolchain.Missing);
        if (java.Version < minimum) Assert.Skip($"The generated Java needs JDK {minimum} or newer (found {java.Version})");
        return java;
    }

    private static GlslToolchain Glsl()
    {
        var glsl = GlslToolchain.Find();
        if (glsl == null) Assert.Skip(GlslToolchain.Missing);
        return glsl;
    }

    /// <summary>Everything a memory layout can hold, at offsets std430 doesn't need to like.</summary>
    private static FormatProject Everything() => Little(
        ("Mode.yaml", "enum: Mode\ntype: u8\nvalues:\n  add: 0\n  subtract: 1\n  last: 255\n"),
        ("Wide.yaml", "enum: Wide\ntype: u32\ndoc: A closed enum above the signed range\nvalues:\n  low: 1\n  high: 0xfffffffe\n"),
        ("Sides.yaml", "enum: Sides\ntype: u16\nflags: true\nvalues:\n  north: 1\n  south: 2\n  east: 4\n"),
        ("Code.yaml", "enum: Code\ntype: i32\nallowUnknown: true\nvalues:\n  none: 0\n  some: -5\n"),
        ("Index.yaml", "alias: Index\ntype: u32\n"),
        ("Corners.yaml", "alias: Corners\ntype: i16[4]\n"),
        ("Point.yaml", "struct: Point\nfields:\n  - x: i32\n  - y: f32\n"),
        ("Tagged.yaml", "struct: Tagged\nfields:\n  - {name: tag, type: u16, const: 0xbeef}\n  - mode: Mode\n  - point: Point\n"),
        ("Primitives.yaml", "struct: Primitives\ndoc: \"All numbers, unaligned\"\nfields:\n  - flag: bool\n  - a: u8\n  - b: i8\n  - c: u16\n  - d: i16be\n" +
                            "  - e: u32\n  - f: i32be\n  - g: u64\n  - h: i64\n  - i: f16\n  - j: f16be\n  - k: f32\n  - l: f32be\n  - m: f64\n  - n: u32be\n"),
        ("Compound.yaml", "struct: Compound\nfields:\n  - mode: Mode\n  - wide: Wide\n  - sides: Sides\n  - code: Code\n  - {name: narrow, type: {type: Wide, as: u64}}\n" +
                          "  - index: Index\n  - corners: Corners\n  - raw: bytes[5]\n  - grid: f32[3][2]\n  - halves: f16[3]\n  - longs: u64be[2]\n" +
                          "  - modes: Mode[3]\n  - flags: bool[2]\n  - points: Point[3]\n  - rows: Point[2][2]\n  - tagged: Tagged\n  - all: Tagged[2]\n" +
                          "  - {name: version, type: u32, const: 7}\n  - {name: kind, type: Mode, const: subtract}\n  - {name: ratio, type: f32, const: 0.25}\n" +
                          "  - {name: both, type: Sides, const: north|east}\n"),
        ("Numbers.yaml", "struct: Numbers\nfields:\n  - count: u16\n  - values: f32[eof]\n"),
        ("Halves.yaml", "struct: Halves\nfields:\n  - values: f16[eof]\n"),
        ("Triples.yaml", "struct: Triples\nfields:\n  - head: u8\n  - values: u32[3][eof]\n"),
        ("Records.yaml", "struct: Records\nfields:\n  - count: u32\n  - records: Tagged[eof]\n"),
        ("Names.yaml", "struct: Names\nfields:\n  - class: u32\n  - writeConstants: u32\n  - sizeOf: u8\n  - sourceY: u32\n  - u8: u8\n  - values: u16[2]\n"));

    [Theory]
    [InlineData("widen")]
    [InlineData("signed")]
    public void JavaAccessorsMatchTheSimulator(string unsigned)
    {
        var failures = MemoryLayoutVerifier.CheckJavaAgainstSimulator(Everything(), Java(unsigned), Jdk(), 15);
        Assert.True(failures.Count == 0, $"{failures.Count} failures:\n" + string.Join("\n", failures.Take(20)));
    }

    [Fact]
    public void JavaClassesHaveSizesOffsetsAndChecks()
    {
        var project = Little(
            ("Mode.yaml", "enum: Mode\ntype: u32\nvalues:\n  add: 0\n  subtract: 1\n"),
            ("Chunk.yaml", "struct: Chunk\nfields:\n  - mode: Mode\n  - sourceOffset: u32\n  - heights: f32[eof]\n"));
        var output = Generated(project, Java());
        var chunk = output.FileOf("Chunk")!;
        Assert.Equal("generated/memory/Chunk.java", chunk.Path);
        Assert.Contains("public static final long SIZE = 8;", chunk.Content);
        Assert.Contains("public static final long ALIGNMENT = 4;", chunk.Content);
        Assert.Contains("public static final long OFFSET_SOURCE_OFFSET = 4;", chunk.Content);
        Assert.Contains("public static final long STRIDE_HEIGHTS = 4;", chunk.Content);
        Assert.Contains("public static long sourceOffset(MemorySegment memory, long at)", chunk.Content);
        Assert.Contains("public enum Mode", output.FileOf("Mode")!.Content);

        var java = Jdk();
        var classes = java.Compile(output, """
            import generated.memory.*;
            import java.lang.foreign.Arena;
            import java.lang.foreign.MemorySegment;

            public final class Harness {
                public static void main(String[] args) {
                    try (Arena arena = Arena.ofConfined()) {
                        MemorySegment memory = arena.allocate(Chunk.sizeOf(3), Chunk.ALIGNMENT);
                        Chunk.mode(memory, 0, Mode.subtract);
                        Chunk.sourceOffset(memory, 0, 4000000000L);
                        Chunk.putHeights(memory, 0, new float[] {9, 1.5f, 2.5f}, 1, 2);
                        Chunk.heights(memory, 0, 2, 3.5f);
                        System.out.println(memory.byteSize() + " " + Chunk.mode(memory, 0) + " " + Chunk.sourceOffset(memory, 0));
                        System.out.println(Chunk.heights(memory, 0, 0) + " " + Chunk.heights(memory, 0, 1) + " " + Chunk.heights(memory, 0, 2));
                        try {
                            Chunk.sourceOffset(memory, 0, -1);
                        } catch (IllegalArgumentException e) {
                            System.out.println(e.getMessage());
                        }
                        try {
                            Chunk.heights(memory, 0, 3);
                        } catch (IndexOutOfBoundsException e) {
                            System.out.println("out of bounds");
                        }
                    }
                }
            }
            """, TestPaths.NewTempDirectory(), release: 22);
        Assert.Equal("20 subtract 4000000000\n1.5 2.5 3.5\n-1 doesn't fit u32\nout of bounds\n", java.Run(classes, "Harness", "").Replace("\r\n", "\n"));
    }

    [Theory]
    [InlineData("  - a: varint32\n", "has the type varint32")]
    [InlineData("  - a: string\n", "has no fixed size")]
    [InlineData("  - a: u8?\n", "has no fixed size")]
    [InlineData("  - a: u8[u16]\n", "has no fixed size")]
    [InlineData("  - a: bytes\n", "has no fixed size")]
    [InlineData("  - a: uuid\n", "has the type uuid")]
    [InlineData("  - n: u8\n  - a: u8[n]\n", "has no fixed size")]
    [InlineData("  - n: u8\n  - {name: a, type: u8, if: \"n > 0\"}\n", "is conditional")]
    [InlineData("  - n: u8\n  - {name: a, type: u8, computed: \"n\"}\n", "is computed")]
    [InlineData("  - a: u8[eof]\n  - b: u8\n", "has to be the last field")]
    [InlineData("  - a: u24\n", "has the type u24: an odd-width integer has no aligned memory layout")]
    [InlineData("  - a: i24be\n", "has the type i24be: an odd-width integer has no aligned memory layout")]
    [InlineData("  - a: u40[2]\n", "has the type u40: an odd-width integer has no aligned memory layout")]
    [InlineData("  - a: Wide\n", "has the type u40be: an odd-width integer has no aligned memory layout")]
    [InlineData("  - {name: a, type: {type: Tiny, as: i40}}\n", "has the type i40: an odd-width integer has no aligned memory layout")]
    [InlineData("  - a: Open\n", "runtime array leaves it without a size")]
    [InlineData("  - a: Open[eof]\n", "runtime array leaves it without a size")]
    [InlineData("  - x: u8\n  - {name: pad, type: {align: 4}}\n", "is an align field; a memory layout has no padding of its own")]
    public void UnsupportedFieldsAreErrors(string fields, string expected)
    {
        var project = Little(("Open.yaml", "struct: Open\nfields:\n  - rest: u8[eof]\n"), ("A.yaml", "struct: A\nfields:\n" + fields),
            ("Wide.yaml", "enum: Wide\ntype: u40be\nvalues:\n  a: 1\n"), ("Tiny.yaml", "enum: Tiny\ntype: u8\nvalues:\n  a: 1\n"));
        foreach (var target in new[] { Java(), Target("glsl") }) Assert.Contains(expected, Errors(project, target));
    }

    [Theory]
    [InlineData("  - a: u8\n  - b: u32\n", "The field b is at offset 1, but std430 needs a multiple of 4: add 3 bytes of padding before it")]
    [InlineData("  - a: u32\n  - b: u8\n", "The size of A, 5 bytes, isn't a multiple of its std430 alignment 4: add 3 bytes of padding at the end")]
    [InlineData("  - a: u16\n  - b: f32[eof]\n", "The field b is at offset 2, but std430 needs a multiple of 4")]
    [InlineData("  - a: u32\n  - b: Odd\n", "The field b holds Odd: The field y is at offset 2")]
    [InlineData("  - a: bool\n", "A bool is 4 bytes in GLSL")]
    [InlineData("  - a: u32be\n", "Shaders read memory in little endian")]
    public void GlslRejectsWhatStd430LaysOutDifferently(string fields, string expected)
    {
        var project = Little(("Odd.yaml", "struct: Odd\nfields:\n  - x: u16\n  - y: u32\n"), ("A.yaml", "struct: A\nfields:\n" + fields));
        Assert.Contains("A: " + expected, Errors(project, Target("glsl")));
    }

    /// <summary>Layouts std430 keeps as they are, with every kind of member GLSL can hold.</summary>
    private static FormatProject Std430() => Little(
        ("Operation.yaml", "enum: Operation\ntype: u32\ndoc: What to do\nvalues:\n  add: 0\n  subtract: 1\n"),
        ("Signed.yaml", "enum: Signed\ntype: i32\nvalues:\n  low: -2147483648\n  high: 5\n"),
        ("Big.yaml", "enum: Big\ntype: u64\nvalues:\n  large: 0x123456789\n"),
        ("Pair.yaml", "struct: Pair\nfields:\n  - x: i32\n  - y: f32\n"),
        ("Wide.yaml", "struct: Wide\nfields:\n  - a: f64\n  - b: u32\n  - {name: pad, type: u32, const: 0}\n"),
        ("Small.yaml", "struct: Small\nfields:\n  - a: u8\n  - b: i8\n  - c: u16\n  - d: i16\n  - e: f16\n  - f: u8[3]\n  - {name: pad, type: u8, const: 0}\n"),
        ("Bytes.yaml", "struct: Bytes\nfields:\n  - raw: bytes[3]\n"),
        ("Everything.yaml", "struct: Everything\ndoc: One of each\nfields:\n  - operation: Operation\n  - signed: Signed\n  - big: Big\n  - u: u64\n  - i: i64\n" +
                            "  - pair: Pair\n  - pairs: Pair[3]\n  - grid: f32[3][2]\n  - wide: Wide[2]\n  - small: Small\n  - bytes: Bytes[2]\n" +
                            "  - {name: end, type: u16, doc: Padding}\n  - {name: more, type: \"u16[2]\"}\n  - {name: filter, type: u64}\n"),
        ("Values.yaml", "struct: Values\nfields:\n  - count: u32\n  - {name: pad, type: u32, const: 0}\n  - wide: Wide[eof]\n"),
        ("Rows.yaml", "struct: Rows\nfields:\n  - rows: i16[3][eof]\n"));

    [Fact]
    public void GlslDeclaresStructsInOrderWithOffsets()
    {
        var output = Generated(Std430(), Target("glsl", new JsonObject { ["file"] = "gpu.glsl" }));
        var file = Assert.Single(output.Files);
        Assert.Equal("gpu.glsl", file.Path);
        Assert.StartsWith("// <auto-generated by format-studio>\n", file.Content);
        Assert.Contains("#ifndef FORMAT_STUDIO_GPU_GLSL\n", file.Content);
        Assert.Contains("#extension GL_EXT_shader_16bit_storage : require\n", file.Content);
        Assert.Contains("const uint Operation_subtract = 1u;", file.Content);
        Assert.Contains("const int Signed_low = int(0x80000000u);", file.Content);
        Assert.Contains("const uint64_t Big_large = 4886718345ul;", file.Content);
        Assert.True(file.Content.IndexOf("struct Pair", StringComparison.Ordinal) < file.Content.IndexOf("struct Everything", StringComparison.Ordinal));
        Assert.Contains("float grid[2][3];", file.Content);
        Assert.Contains("const int Everything_OFFSET_filter = 144;", file.Content);
        Assert.Contains("const int Everything_SIZE = 152;", file.Content);
        Assert.Contains("#define Values_MEMBERS \\\n", file.Content);
        Assert.Contains("const int Values_HEADER_SIZE = 8;", file.Content);
        Assert.Contains("const int Values_STRIDE_wide = 16;", file.Content);
        Assert.Contains("int16_t rows[][3];", file.Content);
        Assert.Contains("struct Pair", output.CodeOf("Pair"));
        Assert.Contains("GLSL reserves the name filter", string.Join("\n", output.Diagnostics));
    }

    [Fact]
    public void GlslCompilerAgreesWithTheLayouts()
    {
        var failures = MemoryLayoutVerifier.CheckGlsl(Std430(), Target("glsl"), Glsl());
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    [Fact]
    public void JavaReadsTheSameStd430Layouts()
    {
        var failures = MemoryLayoutVerifier.CheckJavaAgainstSimulator(Std430(), Java("signed"), Jdk(), 10);
        Assert.True(failures.Count == 0, string.Join("\n", failures.Take(20)));
    }

    [Fact]
    public void CheckingReportsOutdatedOutput()
    {
        var project = Little(("A.yaml", "struct: A\nfields:\n  - a: u32\n"));
        var target = Target("java-memory");
        var output = Generated(project, target);
        Assert.Equal(["missing: "], CodeGeneration.Differences(project, target, output).Select(d => d[..9]));
        CodeGeneration.Write(project, target, output);
        Assert.Empty(CodeGeneration.Differences(project, target, output));
        var path = Path.Combine(project.Directory, "generated", "generated", "A.java");
        File.WriteAllText(path, File.ReadAllText(path).Replace("\n", "\r\n"));
        Assert.Empty(CodeGeneration.Differences(project, target, output));
        File.AppendAllText(path, "// edited\r\n");
        var old = Path.Combine(project.Directory, "generated", "generated", "Old.java");
        File.WriteAllText(old, "// <auto-generated by format-studio>\n");
        File.WriteAllText(Path.Combine(project.Directory, "generated", "generated", "Mine.java"), "class Mine {}\n");
        Assert.Equal([$"differs: {path}", $"no longer generated: {old}"], CodeGeneration.Differences(project, target, output));
        Assert.True(File.Exists(old));
    }
}
