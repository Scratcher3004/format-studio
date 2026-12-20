using System.Text.Json.Nodes;
using FormatStudio.Codegen;
using FormatStudio.Codegen.Docs;
using FormatStudio.Codegen.Memory;
using FormatStudio.Model;
using FormatStudio.Projects;
using FormatStudio.Runtime;
using FormatStudio.Testing;

namespace FormatStudio.Tests;

/// <summary>
/// Compiles the generated code (C# against FormatStudio.Runtime, Java with a JDK, C with a C compiler) and checks it against the simulator:
/// bytes encoded by the simulator from random values must be read and written back unchanged by the generated code.
/// The Java tests are skipped without a JDK (JAVA_HOME, FORMAT_STUDIO_JDK or javac on the PATH), the C tests without a C
/// compiler (FORMAT_STUDIO_CC, CC, or cc, gcc or clang on the PATH).
/// </summary>
public class CodegenTests
{
    public static TheoryData<string> Generators => ["csharp", "csharp-stream", "java-stream"];

    /// <summary>The generators the simulator checks the generated code of, with C (which needs a C compiler).</summary>
    public static TheoryData<string> SimulatorGenerators => ["csharp", "csharp-stream", "java-stream", "c"];

    /// <summary>Java options besides the defaults: unsigned handling and collections.</summary>
    public static TheoryData<string, string> JavaVariants => new()
    {
        { "signed", "list" },
        { "widen", "array" },
        { "signed", "array" },
    };

    private static CodegenTarget Target(string generator, JsonObject? extra = null)
    {
        var options = generator switch
        {
            "java-stream" => new JsonObject { ["package"] = "generated.test", ["registry"] = "TestPackets" },
            "c" => new JsonObject { ["registry"] = "TestPackets" },
            _ => new JsonObject { ["namespace"] = "Generated.Test", ["registry"] = "TestPackets" },
        };
        foreach (var (key, value) in extra ?? []) options[key] = value?.DeepClone();
        return new CodegenTarget { Name = generator, Generator = generator, Output = "generated", Options = options };
    }

    private static JsonObject JavaOptions(string unsigned, string collections) => new() { ["unsigned"] = unsigned, ["collections"] = collections };

    private static JavaToolchain Java()
    {
        var java = JavaToolchain.Find();
        if (java == null) Assert.Skip("No JDK: set JAVA_HOME or FORMAT_STUDIO_JDK, or put javac on the PATH");
        return java;
    }

    private static CToolchain C()
    {
        var c = CToolchain.Find();
        if (c == null) Assert.Skip(CToolchain.Missing);
        return c;
    }

    internal static void AssertMatchesSimulator(FormatProject project, string generator, int iterations, JsonObject? options = null)
    {
        Assert.False(project.Diagnostics.HasErrors, string.Join("\n", project.Diagnostics));
        var failures = generator switch
        {
            "c" => GeneratedCodeVerifier.CheckCAgainstSimulator(project, Target(generator, options), C(), iterations),
            _ when generator.StartsWith("java", StringComparison.Ordinal) =>
                GeneratedCodeVerifier.CheckJavaAgainstSimulator(project, Target(generator, options), Java(), iterations),
            _ => GeneratedCodeVerifier.CheckAgainstSimulator(project, Target(generator, options), typeof(FormatReader).Assembly, iterations),
        };
        Assert.True(failures.Count == 0, $"{failures.Count} failures:\n" + string.Join("\n", failures.Take(20)));
    }

    private static FormatProject Project(string settings, params (string File, string Text)[] types)
    {
        var directory = TestPaths.NewTempDirectory();
        File.WriteAllText(Path.Combine(directory, "p.fstudio.yaml"), settings);
        Directory.CreateDirectory(Path.Combine(directory, "types"));
        foreach (var (file, text) in types) File.WriteAllText(Path.Combine(directory, "types", file), text);
        return FormatProject.Load(directory);
    }

    [Theory]
    [MemberData(nameof(SimulatorGenerators))]
    public void JavaSampleMatchesTheSimulator(string generator)
    {
        AssertMatchesSimulator(FormatProject.Load(TestPaths.JavaSample), generator, 25);
    }

    [Theory]
    [InlineData("java", "csharp")]
    [InlineData("java-network", "csharp")]
    [InlineData("bedrock", "csharp")]
    [InlineData("bedrock-network", "csharp")]
    [InlineData("java", "csharp-stream")]
    [InlineData("bedrock-network", "csharp-stream")]
    [InlineData("java", "java-stream")]
    [InlineData("java-network", "java-stream")]
    [InlineData("bedrock", "java-stream")]
    [InlineData("bedrock-network", "java-stream")]
    public void NbtFlavorsMatchTheSimulator(string flavor, string generator)
    {
        var project = Project($"name: p\ndefaults:\n  nbt: {flavor}\nsources: [types/*.yaml]\n",
            ("A.yaml", "struct: A\nfields:\n  - before: u8\n  - tag: nbt\n  - after: u8\n"));
        AssertMatchesSimulator(project, generator, 40);
    }

    [Theory]
    [MemberData(nameof(SimulatorGenerators))]
    public void UntilArraysAndStringTagsMatchTheSimulator(string generator)
    {
        var project = Project("name: p\ndefaults:\n  endian: big\n  length: varint32\nsources: [types/*.yaml]\n",
            ("Item.yaml", "struct: Item\nfields:\n  - more: bool\n  - value: i16\n"),
            ("Source.yaml", "variant: Source\ntag: string\ncases:\n  - {name: block, tag: \"minecraft:block\", type: i32}\n  - {name: none, tag: \"minecraft:none\"}\n"),
            ("Data.yaml", "variant: Data\ncases:\n  - {name: text, tag: \"mod:text\", type: string}\n  - {name: flag, tag: \"mod:flag\", type: bool}\n"),
            ("A.yaml", "struct: A\nfields:\n  - name: items\n    type: {array: Item, until: \"!more\"}\n  - source: Source\n  - kind: string\n" +
                       "  - name: data\n    type: Data\n    tag: kind\n  - after: u8\n"));
        AssertMatchesSimulator(project, generator, 40);
    }

    [Theory]
    [MemberData(nameof(SimulatorGenerators))]
    public void HalfFloatsAndPaddedStringsMatchTheSimulator(string generator)
    {
        var project = Project("name: p\ndefaults:\n  endian: little\nsources: [types/*.yaml]\n",
            ("A.yaml", "struct: A\nfields:\n  - small: f16\n  - smallBe: f16be\n  - spaced: {string: utf8, length: 6, pad: \" \"}\n" +
                       "  - zeroed: {string: utf8, length: 3, pad: zero}\n  - name: cName\n    type: string\n    length: 8\n    pad: terminated\n" +
                       "  - size: u8\n  - {name: sized, type: {string: utf8, length: \"size % 16\", pad: terminated}}\n  - after: u8\n" +
                       "  - {name: version, type: f16, const: 1.5}\n  - {name: doubled, type: f16, computed: \"small * 2\"}\n" +
                       "  - {name: limited, type: f16be, min: -10, max: 10}\n  - maybe: f16?\n  - {name: positive, type: u8, if: \"small > 0\"}\n"));
        AssertMatchesSimulator(project, generator, 60);
    }

    private static FormatProject CheckedStrings() => Project("name: p\ndefaults:\n  check: strict\nsources: [types/*.yaml]\n",
        ("S.yaml", "struct: S\nfields:\n  - {name: name, type: {string: utf8, length: 4, pad: terminated}}\n" +
                   "  - {name: loose, type: {string: utf8, length: 4, pad: terminated, check: ignore}}\n  - {name: code, type: string, length: 3, pad: \" \"}\n" +
                   "  - {name: region, type: {sized: u8, length: 3, fill: 0xff}}\n"));

    [Theory]
    [InlineData(true, "a|b|ab", "Padding byte 0xff at offset 2 after the string terminator", "Invalid UTF-8 in the string at offset 0",
        "code must not end with its pad character", "Byte 0x00 at offset 2 of the region is not its fill")]
    [InlineData(false, "a|b|ab", "a|b|ab", "\ufffd|b|ab", "6100000062000000616220" + "01ffff", "a|b|ab")]
    public void GeneratedCSharpChecksStrings(bool validate, string clean, string garbage, string invalid, string trailing, string badFill)
    {
        var project = CheckedStrings();
        Assert.Equal(PaddingCheck.Strict, project.Defaults.Check);
        Assert.Contains("check: strict", project.Settings.ToYaml());
        Assert.DoesNotContain("check:", FormatProject.InMemory([]).Settings.ToYaml());
        var output = CodeGeneration.Generate(project, Target("csharp", new JsonObject { ["validateStrings"] = validate }));
        Assert.False(output.Diagnostics.HasErrors, string.Join("\n", output.Diagnostics));
        var assembly = GeneratedCodeVerifier.Compile(output, """
            using FormatStudio.Runtime;
            public static class Harness {
              public static string Read(string hex) {
                try {
                  var reader = new FormatReader(System.Convert.FromHexString(hex));
                  var s = global::Generated.Test.S.Read(ref reader);
                  return s.name + "|" + s.loose + "|" + s.code;
                } catch (FormatDataException e) { return e.Message; }
              }
              public static string Write(string code) {
                try {
                  var s = new global::Generated.Test.S { name = "a", loose = "b", code = code, region = 1 };
                  var buffer = new System.Buffers.ArrayBufferWriter<byte>();
                  var writer = new FormatWriter(buffer);
                  s.Write(ref writer);
                  return System.Convert.ToHexStringLower(buffer.WrittenSpan);
                } catch (FormatDataException e) { return e.Message; }
              }
            }
            """, typeof(FormatReader).Assembly);
        var harness = assembly.GetType("Harness")!;
        string Read(string hex) => (string)harness.GetMethod("Read")!.Invoke(null, [hex])!;
        Assert.Equal(clean, Read("6100000062000000616220" + "01ffff"));
        Assert.Equal("a|b|ab", Read("610000006200ff00616220" + "01ffff"));
        Assert.Equal(garbage, Read("6100ff0062000000616220" + "01ffff"));
        Assert.Equal(invalid, Read("ff00000062000000616220" + "01ffff"));
        Assert.Equal(badFill, Read("6100000062000000616220" + "01ff00"));
        Assert.Equal(trailing, (string)harness.GetMethod("Write")!.Invoke(null, ["ab "])!);
        Assert.Equal("6100000062000000616220" + "01ffff", (string)harness.GetMethod("Write")!.Invoke(null, ["ab"])!);
    }

    [Fact]
    public void GeneratedJavaChecksStrings()
    {
        var java = Java();
        var output = CodeGeneration.Generate(CheckedStrings(), Target("java-stream"));
        Assert.False(output.Diagnostics.HasErrors, string.Join("\n", output.Diagnostics));
        var classes = java.Compile(output, """
            import formatstudio.runtime.*;
            import generated.test.*;

            public final class Harness {
                static String read(int... data) {
                    byte[] bytes = new byte[data.length];
                    for (int i = 0; i < data.length; i++) bytes[i] = (byte) data[i];
                    try {
                        S s = S.read(new FormatReader(bytes));
                        return s.name + "|" + s.loose + "|" + s.code;
                    } catch (Exception e) {
                        return e.getMessage();
                    }
                }

                static String write(String code) {
                    S s = new S();
                    s.name = "a";
                    s.loose = "b";
                    s.code = code;
                    s.region = 1;
                    try {
                        java.io.ByteArrayOutputStream out = new java.io.ByteArrayOutputStream();
                        s.write(new FormatWriter(out));
                        return out.size() + " bytes";
                    } catch (Exception e) {
                        return e.getMessage();
                    }
                }

                public static void main(String[] args) throws Exception {
                    System.out.println(read(0x61, 0, 0, 0, 0x62, 0, 0xff, 0, 0x61, 0x62, 0x20, 1, 0xff, 0xff));
                    System.out.println(read(0x61, 0, 0xff, 0, 0x62, 0, 0, 0, 0x61, 0x62, 0x20, 1, 0xff, 0xff));
                    System.out.println(read(0xff, 0, 0, 0, 0x62, 0, 0, 0, 0x61, 0x62, 0x20, 1, 0xff, 0xff));
                    System.out.println(read(0x61, 0, 0, 0, 0x62, 0, 0, 0, 0x61, 0x62, 0x20, 1, 0xff, 0));
                    System.out.println(write("ab "));
                    System.out.println(write("ab"));
                }
            }
            """, TestPaths.NewTempDirectory());
        Assert.Equal("a|b|ab\nPadding byte 0xff at offset 2 after the string terminator\nInvalid UTF-8 in the string at offset 0\n" +
                     "Byte 0x00 at offset 2 of the region is not its fill\ncode must not end with its pad character\n14 bytes\n", java.Run(classes, "Harness", "").Replace("\r\n", "\n"));
    }

    [Theory]
    [MemberData(nameof(SimulatorGenerators))]
    public void FilledRegionsMatchTheSimulator(string generator)
    {
        var project = Project("name: p\ndefaults:\n  endian: little\n  check: strict\nsources: [types/*.yaml]\n",
            ("A.yaml", "struct: A\nfields:\n  - {name: name, type: {sized: {string: utf8, length: u8}, length: 8, fill: zero}}\n" +
                       "  - {name: marked, type: {sized: u16, length: 5, fill: 0xdead}}\n  - size: u8\n" +
                       "  - {name: block, type: {sized: i32be, length: \"size % 8 + 4\", fill: 0xff}}\n  - after: u8\n"));
        AssertMatchesSimulator(project, generator, 60);
    }

    [Theory]
    [MemberData(nameof(SimulatorGenerators))]
    public void AsciiAndLatin1MatchTheSimulator(string generator)
    {
        var project = Project("name: p\ndefaults:\n  string: ascii\n  length: u8\nsources: [types/*.yaml]\n",
            ("Mark.yaml", "variant: Mark\ntag: string\ncases:\n  - {name: a, tag: alpha, type: u8}\n  - {name: b, tag: beta}\n"),
            ("A.yaml", "struct: A\nfields:\n  - plain: string\n  - {name: wide, type: {string: latin1, length: u16}}\n" +
                       "  - {name: zero, type: {string: ascii, length: zero}}\n  - {name: padded, type: {string: latin1, length: 6, pad: \" \"}}\n" +
                       "  - {name: cName, type: {string: ascii, length: 6, pad: terminated}}\n" +
                       "  - {name: mccs, type: {sized: {string: ascii, length: u8}, length: 8, fill: zero, check: strict}}\n" +
                       "  - mark: Mark\n  - {name: rest, type: {string: latin1, length: eof}}\n"));
        AssertMatchesSimulator(project, generator, 60);
    }

    [Fact]
    public void GeneratedCodeWritesOnlyWhatTheEncodingHas()
    {
        var project = Project("name: p\nsources: [types/*.yaml]\n",
            ("T.yaml", "struct: T\nfields:\n  - {name: a, type: {string: ascii, length: u8}}\n  - {name: l, type: {string: latin1, length: u8}}\n"));
        var output = CodeGeneration.Generate(project, Target("csharp"));
        Assert.False(output.Diagnostics.HasErrors, string.Join("\n", output.Diagnostics));
        var assembly = GeneratedCodeVerifier.Compile(output, """
            using FormatStudio.Runtime;
            public static class Harness {
              public static string Write(string a, string l) {
                try {
                  var t = new global::Generated.Test.T { a = a, l = l };
                  var buffer = new System.Buffers.ArrayBufferWriter<byte>();
                  var writer = new FormatWriter(buffer);
                  t.Write(ref writer);
                  return System.Convert.ToHexStringLower(buffer.WrittenSpan);
                } catch (FormatDataException e) { return e.Message; }
              }
              public static string Read(string hex) {
                try {
                  var reader = new FormatReader(System.Convert.FromHexString(hex));
                  var t = global::Generated.Test.T.Read(ref reader);
                  return t.a + "|" + t.l;
                } catch (FormatDataException e) { return e.Message; }
              }
            }
            """, typeof(FormatReader).Assembly);
        var harness = assembly.GetType("Harness")!;
        string Write(string a, string l) => (string)harness.GetMethod("Write")!.Invoke(null, [a, l])!;
        string Read(string hex) => (string)harness.GetMethod("Read")!.Invoke(null, [hex])!;
        Assert.Equal("01610 1e9".Replace(" ", ""), Write("a", "\u00e9"));
        Assert.Equal("'\u00e9' can't be written as ASCII", Write("\u00e9", "e"));
        Assert.Equal("'\u20ac' can't be written as Latin-1", Write("a", "\u20ac"));
        Assert.Equal("a|\u00e9", Read("016101e9"));
        Assert.Equal("Invalid ASCII in the string at offset 1", Read("018001e9"));
    }

    [Theory]
    [MemberData(nameof(SimulatorGenerators))]
    public void StringsWithAMaxMatchTheSimulator(string generator)
    {
        var project = Project("name: p\nsources: [types/*.yaml]\n",
            ("A.yaml", "struct: A\nfields:\n  - {name: name, type: {string: utf8, max: 5}}\n  - {name: tags, type: {array: {string: ascii, length: u8, max: 3}}}\n" +
                       "  - {name: label, type: {string: utf8, length: zero, max: 4}}\n  - {name: code, type: {string: latin1, length: 8, pad: terminated, max: 6}}\n"));
        AssertMatchesSimulator(project, generator, 60);
    }

    private static FormatProject MaxNames() => Project("name: p\nsources: [types/*.yaml]\n",
        ("N.yaml", "struct: N\nfields:\n  - {name: name, type: {string: utf8, max: 3}}\n"));

    [Fact]
    public void GeneratedCSharpChecksTheMax()
    {
        var output = CodeGeneration.Generate(MaxNames(), Target("csharp"));
        var assembly = GeneratedCodeVerifier.Compile(output, """
            using FormatStudio.Runtime;
            public static class Harness {
              public static string Read(string hex) {
                try {
                  var reader = new FormatReader(System.Convert.FromHexString(hex));
                  return global::Generated.Test.N.Read(ref reader).name;
                } catch (FormatDataException e) { return e.Message; }
              }
              public static string Write(string name) {
                try {
                  var writer = new FormatWriter(new System.Buffers.ArrayBufferWriter<byte>());
                  new global::Generated.Test.N { name = name }.Write(ref writer);
                  return "ok";
                } catch (FormatDataException e) { return e.Message; }
              }
            }
            """, typeof(FormatReader).Assembly);
        var harness = assembly.GetType("Harness")!;
        string Read(string hex) => (string)harness.GetMethod("Read")!.Invoke(null, [hex])!;
        Assert.Equal("abc", Read("03616263"));
        Assert.Equal("name has 4 characters, more than 3", Read("0461626364"));
        Assert.NotEqual("abc", Read("0a" + new string('6', 20)));
        Assert.Equal("name has more than 3 characters", (string)harness.GetMethod("Write")!.Invoke(null, ["abcd"])!);
    }

    [Fact]
    public void GeneratedJavaChecksTheMax()
    {
        var java = Java();
        var classes = java.Compile(CodeGeneration.Generate(MaxNames(), Target("java-stream")), """
            import formatstudio.runtime.*;
            import generated.test.*;

            public final class Harness {
                static String read(int... data) {
                    byte[] bytes = new byte[data.length];
                    for (int i = 0; i < data.length; i++) bytes[i] = (byte) data[i];
                    try {
                        return N.read(new FormatReader(bytes)).name;
                    } catch (Exception e) {
                        return e.getMessage();
                    }
                }

                public static void main(String[] args) throws Exception {
                    System.out.println(read(3, 0x61, 0x62, 0x63));
                    System.out.println(read(4, 0x61, 0x62, 0x63, 0x64));
                    N n = new N();
                    n.name = "abcd";
                    try {
                        n.write(new FormatWriter(new java.io.ByteArrayOutputStream()));
                    } catch (FormatDataException e) {
                        System.out.println(e.getMessage());
                    }
                }
            }
            """, TestPaths.NewTempDirectory());
        Assert.Equal("abc\nname has 4 characters, more than 3\nname has more than 3 characters\n", java.Run(classes, "Harness", "").Replace("\r\n", "\n"));
    }

    [Theory]
    [InlineData("list")]
    [InlineData("array")]
    public void JavaRecordsMatchTheSimulator(string collections)
    {
        AssertMatchesSimulator(FormatProject.Load(TestPaths.JavaSample), "java-stream", 10, new JsonObject { ["records"] = true, ["collections"] = collections });
    }

    [Fact]
    public void JavaRecordsHaveComponentsAndAccessors()
    {
        var project = Project("name: p\nsources: [types/*.yaml]\n",
            ("Point.yaml", "struct: Point\ndoc: A point\nfields:\n  - x: i32\n  - {name: hashCode, type: i32, doc: Not Object's}\n"),
            ("Steps.yaml", "struct: Steps\nfields:\n  - {name: steps, type: {array: Point, until: \"x == 0\"}}\n  - {name: extra, type: u8, if: \"steps[0].x > 1\"}\n"),
            ("Hello.yaml", "packet: Hello\nid: 1\nfields:\n  - {name: count, type: u8, computed: len(name)}\n  - {name: name, type: string, length: count}\n"));
        var output = CodeGeneration.Generate(project, Target("java-stream", new JsonObject { ["records"] = true }));
        Assert.Empty(output.Diagnostics.Where(d => d.Severity == Severity.Error));
        var point = output.FileOf("Point")!.Content;
        Assert.Contains("public record Point(int x, int hashCodeValue) implements FormatSerializable", point);
        Assert.Contains(" * @param hashCodeValue Not Object's Wire: i32.", point);
        Assert.Contains("return new Point(__x, __hashCodeValue);", point);
        Assert.Contains("writer.writeI32LE(this.x);", point);
        var steps = output.FileOf("Steps")!.Content;
        Assert.Contains(".x() == 0L", steps);
        Assert.Contains(".get((int)0L).x()", steps);
        Assert.Contains("public record Hello(String name) implements FormatPacket", output.FileOf("Hello")!.Content);
        AssertMatchesSimulator(project, "java-stream", 10, new JsonObject { ["records"] = true });
    }

    /// <summary>Definitions named like members the generators give them, and types hidden by a variant's nested enum Case.</summary>
    private static readonly (string File, string Text)[][] NameClashProjects =
    [
        [
            ("Read.yaml", "struct: Read\nfields:\n  - a: u8\n  - ReadType: u8\n"),
            ("Write.yaml", "bitfield: Write\ntype: u8\nfields:\n  - {name: low, bits: 4}\n  - {name: high, bits: 4}\n"),
            ("Kind.yaml", "variant: Kind\ntag: u8\ncases:\n  - {name: A, tag: 1, type: u8}\n  - {name: b, tag: 2}\n"),
            ("WriteContent.yaml", "variant: WriteContent\ntag: u8\ncases:\n  - {name: a, tag: 1, type: u16}\n"),
            ("FromA.yaml", "variant: FromA\ntag: u8\ncases:\n  - {name: A, tag: 1, type: u8}\n"),
            ("CaseOf.yaml", "variant: CaseOf\ntag: string\ncases:\n  - {name: a, tag: alpha, type: u8}\n"),
            ("Factories.yaml", "variant: Factories\ntag: u8\ncases:\n  - {name: B, tag: 1, type: u16}\n  - {name: FromB, tag: 2, type: u8}\n"),
            ("Id.yaml", "packet: Id\nid: 1\nfields:\n  - a: u8\n"),
            ("PacketId.yaml", "packet: PacketId\nid: 2\nfields:\n  - a: u8\n"),
        ],
        [
            ("Case.yaml", "variant: Case\ntag: u8\ncases:\n  - {name: x, tag: 1, type: u8}\n"),
            ("User.yaml", "struct: User\nfields:\n  - c: Case\n"),
        ],
        [
            ("Case.yaml", "enum: Case\ntype: u8\nvalues:\n  a: 0\n  b: 5\n"),
            ("V.yaml", "variant: V\ntag: u8\ncases:\n  - {name: x, tag: 1, type: Case}\n  - {name: y, tag: 2, type: Box}\n"),
            ("Box.yaml", "struct: Box\nfields:\n  - c: Case\n"),
        ],
    ];

    public static TheoryData<string, int> NameClashCases()
    {
        var data = new TheoryData<string, int>();
        foreach (var generator in new[] { "csharp", "csharp-stream", "java-stream" })
            for (var i = 0; i < NameClashProjects.Length; i++) data.Add(generator, i);
        return data;
    }

    [Theory]
    [MemberData(nameof(NameClashCases))]
    public void NamesThatClashWithGeneratedMembersStillWork(string generator, int index)
    {
        var project = Project("name: p\nsources: [types/*.yaml]\n", NameClashProjects[index]);
        AssertMatchesSimulator(project, generator, 30);
        var warnings = CodeGeneration.Generate(project, Target(generator)).Diagnostics.Where(d => d.Severity == Severity.Warning).Select(d => d.Message).ToList();
        if (generator.StartsWith("csharp", StringComparison.Ordinal) && index == 0)
        {
            Assert.Contains("Read: named ReadType in C#, since Read is a member the generator gives the type", warnings);
            Assert.Equal(8, warnings.Count(m => m.Contains("in C#")));
        }

        if (index == 1) Assert.Contains(warnings, m => m.StartsWith(generator == "java-stream" ? "Case: named CaseType in Java" : "Case: named CaseType in C#", StringComparison.Ordinal));
    }

    /// <summary>Most of the DSL in one project: every primitive, enums of all sorts, bit fields, variants, collections, expressions.</summary>
    internal static FormatProject KitchenSink() => Project("name: p\ndefaults:\n  endian: little\n  length: varuint32\nsources: [types/*.yaml]\n",
        ("Color.yaml", "enum: Color\ntype: u8\nvalues:\n  red: 0\n  green: 1\n  value: 2\n"),
        ("Perms.yaml", "enum: Perms\ntype: u16\nflags: true\nvalues:\n  read: 1\n  write: 2\n  exec: 4\n"),
        ("Mode.yaml", "enum: Mode\ntype: zigzag32\nallowUnknown: true\nvalues:\n  idle: 0\n  busy: 1\n"),
        ("Packed.yaml", "bitfield: Packed\ntype: u32\nfields:\n  - {name: enabled, bits: 1, type: bool}\n  - {name: color, bits: 2, type: Color}\n" +
                        "  - {name: delta, bits: 5, signed: true}\n  - {name: mode, bits: 2, type: Mode}\n  - {name: rest, bits: 22}\n"),
        ("Shape.yaml", "variant: Shape\ntag: {type: Color, as: varuint32}\ncases:\n  - {name: none, tag: red}\n  - {name: circle, tag: green, type: f32}\n" +
                       "  - {name: label, tag: value, type: string}\n"),
        ("Event.yaml", "variant: Event\ntag: u8\ncases:\n  - {name: ping, tag: 1, type: i64}\n  - {name: tree, tag: 2, type: Tree}\n  - {name: stop, tag: 3}\n"),
        ("Tree.yaml", "struct: Tree\nfields:\n  - value: i16\n  - name: children\n    type: Tree[]\n    maxItems: 3\n"),
        ("Entry.yaml", "struct: Entry\nfields:\n  - id: uuid\n  - idBe: uuidbe\n  - scores: {map: {key: string, value: i32be}}\n  - maybe: u32?\n" +
                       "  - maybeText: {optional: string}\n  - pos: {fixed: i32, fraction: 5}\n  - inner: {sized: Tree, length: u16}\n" +
                       "  - nested: u8[][]\n  - perms: Perms\n  - mode: Mode\n  - wide: {type: Color, as: varint32}\n  - big: u64\n  - small: i8\n" +
                       "  - half: u16be\n  - word: varuint64\n  - zz: zigzag64\n  - z32: zigzag32\n  - ratio: f64\n  - packed: Packed\n  - shape: Shape\n" +
                       "  - event: Event\n  - signed: i32\n  - unsigned: u32\n  - vu: varuint32\n  - vi: varint64\n  - fixedBytes: bytes[4]\n" +
                       "  - fixedItems: i16[2]\n  - prefixed: u8[u16]\n"),
        ("Header.yaml", "struct: Header\nfields:\n  - {name: magic, type: u16, const: 0xCAFE}\n  - {name: version, type: string, const: v1}\n" +
                        "  - {name: count, type: varint32, computed: len(items)}\n  - {name: hasNote, type: bool, computed: note != null}\n" +
                        "  - kind: Color\n  - {name: items, type: \"i32[count]\"}\n  - {name: note, type: string, if: hasNote}\n" +
                        "  - {name: extra, type: u8, if: \"kind == Color::green\"}\n  - {name: label, type: {string: utf8, length: zero}}\n" +
                        "  - {name: textLen, type: u8, computed: \"len(scores) * 2\"}\n  - {name: scores, type: \"u16[textLen / 2]\"}\n" +
                        "  - {name: tagNum, type: u8, computed: tagof(shape)}\n  - shape: Shape\n  - tail: bytes[eof]\n"),
        ("PMode.yaml", "enum: PMode\ntype: u8\nvalues:\n  off: 0\n  on: 1\n"),
        ("PSection.yaml", "struct: PSection\nparams: {size: u8, wide: bool, mode: PMode}\nfields:\n  - {name: items, type: \"u8[size]\"}\n" +
                          "  - {name: extra, type: u16, if: wide}\n  - {name: tail, type: u8, if: \"mode == PMode::on\"}\n" +
                          "  - {name: doubled, type: u16, computed: \"size * 2\"}\n  - {name: small, type: i8, if: \"size > 1 && !wide\"}\n"),
        ("PContainer.yaml", "struct: PContainer\nfields:\n  - size: u8\n  - wide: bool\n  - first: \"PSection(size, wide, PMode::on)\"\n" +
                            "  - second: \"PSection(size & 7, false, PMode::off)\"\n  - rest: \"PSection(2, true, PMode::off)[2]\"\n" +
                            "  - maybe: \"PSection(1, wide, PMode::on)?\"\n"),
        ("Flagged.yaml", "struct: Flagged\nfields:\n  - packed: Packed\n  - {name: doubled, type: i32, computed: \"packed.delta * 2\"}\n" +
                         "  - {name: extra, type: u8, if: packed.enabled}\n  - {name: green, type: u16, if: \"packed.color == Color::green\"}\n" +
                         "  - {name: items, type: \"u8[packed.rest & 3]\"}\n"),
        ("Rest.yaml", "struct: Rest\nfields:\n  - head: u8\n  - items: i16[eof]\n"),
        ("Ping.yaml", "packet: Ping\nid: 5\nfields:\n  - time: i64\n"));

    [Theory]
    [MemberData(nameof(SimulatorGenerators))]
    public void KitchenSinkMatchesTheSimulator(string generator)
    {
        AssertMatchesSimulator(KitchenSink(), generator, 30);
    }

    /// <summary><c>min</c>, <c>max</c> and <c>bitlen</c> in a length, a condition and computed fields, with integers of several widths.</summary>
    private static FormatProject ExpressionFunctions() => Project("name: p\ndefaults:\n  endian: little\n  length: varuint32\nsources: [types/*.yaml]\n",
        ("Funcs.yaml", "struct: Funcs\nfields:\n  - n: u8\n  - m: i16\n  - small: i8\n  - big: u64\n  - flag: bool\n" +
                       "  - {name: items, type: \"u8[min(n, 4)]\"}\n" +
                       "  - {name: text, type: {string: utf8, length: \"max(bitlen(n), 1)\"}}\n" +
                       "  - {name: extra, type: u16, if: \"bitlen(m & 255) > 4 && min(n, 10) < max(n, 5)\"}\n" +
                       "  - {name: other, type: u8, if: \"max(small, -3, 0) == 0 || !flag\"}\n" +
                       "  - {name: width, type: u8, computed: \"bitlen(max(m, 0)) + bitlen(n)\"}\n" +
                       "  - {name: ceilLog, type: u8, computed: \"bitlen(max(n, 1) - 1)\"}\n" +
                       "  - {name: capped, type: u8, computed: \"min(len(items), 255, n)\"}\n" +
                       "  - {name: floor, type: i16, computed: \"max(m, small, -1000)\"}\n" +
                       "  - {name: bigBits, type: u8, computed: \"bitlen(big)\"}\n" +
                       "  - {name: shifted, type: i64, computed: \"max(1, 2, 3) << bitlen(n)\"}\n" +
                       "  - {name: flagBits, type: u8, computed: \"bitlen(flag) + min(flag, 7) + bitlen(len(text))\"}\n" +
                       "  - {name: ratio, type: f64, computed: \"min(n, 2.5) + max(0.5, small)\"}\n"));

    [Theory]
    [MemberData(nameof(Generators))]
    public void ExpressionFunctionsMatchTheSimulator(string generator)
    {
        AssertMatchesSimulator(ExpressionFunctions(), generator, 80);
    }

    [Theory]
    [MemberData(nameof(JavaVariants))]
    public void ExpressionFunctionsFollowTheJavaOptions(string unsigned, string collections)
    {
        AssertMatchesSimulator(ExpressionFunctions(), "java-stream", 30, JavaOptions(unsigned, collections));
    }

    [Fact]
    public void ExpressionFunctionsAreTranslatedToRuntimeCalls()
    {
        var project = ExpressionFunctions();
        var java = CodeGeneration.Generate(project, Target("java-stream")).FileOf("Funcs")!.Content;
        Assert.Contains("Long.numberOfLeadingZeros(", java);
        var csharp = CodeGeneration.Generate(project, Target("csharp")).FileOf("Funcs")!.Content;
        Assert.Contains("global::System.Numerics.BitOperations.LeadingZeroCount(", csharp);
    }

    /// <summary>The 24 and 40 bit integers in every place an integer can go (the C generator doesn't implement them yet, see <see cref="CGeneratorTests"/>).</summary>
    private static FormatProject OddWidthIntegers() => Project("name: p\ndefaults:\n  endian: little\n  length: varuint32\nsources: [types/*.yaml]\n",
        ("Id.yaml", "enum: Id\ntype: u24\nvalues:\n  low: 1\n  high: 16777215\n"),
        ("Open.yaml", "enum: Open\ntype: i40be\nallowUnknown: true\nvalues:\n  none: 0\n  back: -1\n  big: 549755813887\n"),
        ("Tiny.yaml", "enum: Tiny\ntype: u8\nvalues:\n  a: 1\n  b: 2\n"),
        ("Wide.yaml", "bitfield: Wide\ntype: u40be\nfields:\n  - {name: top, bits: 8}\n  - {name: middle, bits: 24, signed: true}\n  - {name: low, bits: 8}\n"),
        ("Signed.yaml", "bitfield: Signed\ntype: i24\nfields:\n  - {name: flag, bits: 1, type: bool}\n  - {name: rest, bits: 23}\n"),
        ("Shape.yaml", "variant: Shape\ntag: u24be\ncases:\n  - {name: none, tag: 0}\n  - {name: big, tag: 70000, type: i40}\n  - {name: small, tag: 3, type: u24}\n"),
        ("Odd.yaml", "struct: Odd\nfields:\n  - a: u24\n  - b: i24\n  - c: u40\n  - d: i40\n  - e: u24be\n  - f: i24be\n  - g: u40be\n  - h: i40be\n" +
                     "  - id: Id\n  - open: Open\n  - {name: wide, type: {type: Tiny, as: u24be}}\n  - {name: narrow, type: {type: Id, as: u40le}}\n" +
                     "  - packed: Wide\n  - signed: Signed\n  - shape: Shape\n  - {name: text, type: {string: utf8, length: u24}}\n" +
                     "  - {name: items, type: \"i24[i40be]\"}\n  - {name: pos, type: {fixed: i40, fraction: 8}}\n  - {name: pair, type: \"u40[2]\"}\n" +
                     "  - {name: map, type: {map: {key: u24, value: i40}, length: u24be}}\n  - maybe: i24?\n" +
                     "  - {name: limited, type: u24, min: 5, max: 100000}\n  - {name: limitedSigned, type: i40, min: -5000000000, max: 5000000000}\n" +
                     "  - {name: magic, type: u24, const: 0xABCDEF}\n  - {name: negative, type: i40, const: -7}\n" +
                     "  - {name: count, type: u24, computed: \"len(items)\"}\n  - {name: low, type: u24, computed: \"a & 65535\"}\n" +
                     "  - {name: extra, type: u24, if: \"a > 100000\"}\n  - {name: sized, type: {sized: u24, length: u24}}\n"));

    [Theory]
    [MemberData(nameof(Generators))]
    public void OddWidthIntegersMatchTheSimulator(string generator)
    {
        AssertMatchesSimulator(OddWidthIntegers(), generator, 60);
    }

    [Theory]
    [MemberData(nameof(JavaVariants))]
    public void OddWidthIntegersFollowTheJavaOptions(string unsigned, string collections)
    {
        AssertMatchesSimulator(OddWidthIntegers(), "java-stream", 30, JavaOptions(unsigned, collections));
    }

    [Theory]
    [InlineData("list")]
    [InlineData("array")]
    public void OddWidthIntegersFollowTheCheckedJavaOption(string collections)
    {
        AssertMatchesSimulator(OddWidthIntegers(), "java-stream", 30, JavaOptions("checked", collections));
    }

    [Fact]
    public void OddWidthIntegersWorkInJavaRecords()
    {
        AssertMatchesSimulator(OddWidthIntegers(), "java-stream", 30, new JsonObject { ["records"] = true });
        AssertMatchesSimulator(OddWidthIntegers(), "java-stream", 30, new JsonObject { ["records"] = true, ["unsigned"] = "signed", ["collections"] = "array" });
    }

    [Fact]
    public void OddWidthIntegersGetTheTypesOfTheirSize()
    {
        var project = OddWidthIntegers();
        var java = CodeGeneration.Generate(project, Target("java-stream", JavaOptions("widen", "list"))).FileOf("Odd")!.Content;
        Assert.Contains("public int a;", java);
        Assert.Contains("public int b;", java);
        Assert.Contains("public long c;", java);
        Assert.Contains("public long d;", java);
        Assert.Contains("reader.readU24LE()", java);
        Assert.Contains("reader.readI40BE()", java);
        Assert.Contains("writer.writeU40BE(", java);
        var signed = CodeGeneration.Generate(project, Target("java-stream", JavaOptions("signed", "list"))).FileOf("Odd")!.Content;
        Assert.Contains("public int a;", signed);
        Assert.Contains("public long c;", signed);
        var csharp = CodeGeneration.Generate(project, Target("csharp")).FileOf("Odd")!.Content;
        Assert.Contains("reader.ReadU24LE()", csharp);
        Assert.Contains("reader.ReadI40BE()", csharp);
        Assert.Contains("writer.WriteI24LE(", csharp);
    }

    [Theory]
    [MemberData(nameof(JavaVariants))]
    public void JavaOptionsMatchTheSimulator(string unsigned, string collections)
    {
        AssertMatchesSimulator(KitchenSink(), "java-stream", 30, JavaOptions(unsigned, collections));
        AssertMatchesSimulator(FormatProject.Load(TestPaths.JavaSample), "java-stream", 10, JavaOptions(unsigned, collections));
    }

    [Fact]
    public void JavaTypesFollowTheUnsignedOption()
    {
        var project = KitchenSink();
        string Code(string unsigned, string collections, string type) =>
            CodeGeneration.Generate(project, Target("java-stream", JavaOptions(unsigned, collections))).FileOf(type)!.Content;

        var widened = Code("widen", "list", "Entry");
        Assert.Contains("public long unsigned;", widened);
        Assert.Contains("public int half;", widened);
        Assert.Contains("public java.util.List<java.util.List<Integer>> nested;", widened);
        Assert.Contains("public int perms;", widened);
        var signed = Code("signed", "array", "Entry");
        Assert.Contains("public int unsigned;", signed);
        Assert.Contains("public short half;", signed);
        Assert.Contains("public byte[][] nested;", signed);
        Assert.Contains("public short perms;", signed);
        Assert.Contains("public int mode;", signed);

        // Enums use their own type: u8 → int (widen) or byte (signed), zigzag32 → int.
        Assert.Contains("public final int value;", Code("widen", "list", "Color"));
        Assert.Contains("public final byte value;", Code("signed", "list", "Color"));
        Assert.Contains("public static final int busy = 1;", Code("widen", "list", "Mode"));
        Assert.Contains("public static final short exec = (short) 4L;", Code("signed", "list", "Perms"));

        Assert.Contains("doesn't fit a int", Code("checked", "list", "Entry"));
        Assert.DoesNotContain("doesn't fit", Code("signed", "list", "Entry"));
    }

    [Fact]
    public void WidenedU64IsAWarning()
    {
        var project = KitchenSink();
        var widened = CodeGeneration.Generate(project, Target("java-stream"));
        var warnings = widened.Diagnostics.Where(d => d.Severity == Severity.Warning && d.Message.Contains("64-bit unsigned")).Select(d => d.Message).ToList();
        Assert.Equal(2, warnings.Count);
        Assert.Contains(warnings, m => m.StartsWith("Entry.big:", StringComparison.Ordinal));
        Assert.Contains(warnings, m => m.StartsWith("Entry.word:", StringComparison.Ordinal));
        var signed = CodeGeneration.Generate(project, Target("java-stream", JavaOptions("signed", "list")));
        Assert.DoesNotContain(signed.Diagnostics, d => d.Message.Contains("64-bit unsigned"));
    }

    [Fact]
    public void CheckedUnsignedValuesRejectLargeValues()
    {
        var java = Java();
        var project = Project("name: p\nsources: [types/*.yaml]\n",
            ("Small.yaml", "struct: Small\nfields:\n  - a: u8\n  - b: u32be\n  - c: varuint64\n"));
        var output = CodeGeneration.Generate(project, Target("java-stream", JavaOptions("checked", "list")));
        Assert.False(output.Diagnostics.HasErrors, string.Join("\n", output.Diagnostics));
        var classes = java.Compile(output, """
            import formatstudio.runtime.*;
            import generated.test.*;

            public final class Harness {
                static String read(byte[] data) {
                    try {
                        Small small = Small.read(new FormatReader(data));
                        return small.a + "," + small.b + "," + small.c;
                    } catch (Exception e) {
                        return e.getMessage();
                    }
                }

                public static void main(String[] args) throws Exception {
                    System.out.println(read(new byte[] {127, 0x7F, -1, -1, -1, 5}));
                    System.out.println(read(new byte[] {-128, 0, 0, 0, 0, 0}));
                    System.out.println(read(new byte[] {1, -128, 0, 0, 0, 0}));
                    Small small = new Small();
                    small.a = -1;
                    try {
                        small.write(new FormatWriter(new java.io.ByteArrayOutputStream()));
                    } catch (FormatDataException e) {
                        System.out.println(e.getMessage());
                    }
                }
            }
            """, TestPaths.NewTempDirectory());
        Assert.Equal("127,2147483647,5\na doesn't fit a byte\nb doesn't fit a int\na must not be negative (it is unsigned)\n",
            java.Run(classes, "Harness", ""));
    }

    [Fact]
    public void SkippedDefinitionsAreReferencedButNotGenerated()
    {
        var project = Project("name: p\nsources: [types/*.yaml]\ncodegen:\n  - {name: main, generator: csharp, output: out}\n  - {name: other, generator: csharp, output: out2}\n",
            ("Hand.yaml", "struct: Hand\nskipCodegen: true\nfields:\n  - a: u8\n"),
            ("JavaOnly.yaml", "struct: JavaOnly\nskipCodegen: [java-stream, other]\nfields:\n  - a: u8\n"),
            ("User.yaml", "struct: User\nfields:\n  - hand: Hand\n  - j: JavaOnly\n"));
        Assert.False(project.Diagnostics.HasErrors, string.Join("\n", project.Diagnostics));
        Assert.Equal(CodegenSkip.Everywhere, project.Types["Hand"].SkipCodegen);

        CodegenTarget Named(string name) => project.Settings.Codegen.Single(t => t.Name == name);
        var main = CodeGeneration.Generate(project, Named("main"));
        Assert.Null(main.FileOf("Hand"));
        Assert.NotNull(main.FileOf("JavaOnly"));
        Assert.Contains("Hand.Read(", main.FileOf("User")!.Content);
        Assert.Null(CodeGeneration.Generate(project, Named("other")).FileOf("JavaOnly"));
        Assert.Null(CodeGeneration.Generate(project, Target("java-stream")).FileOf("JavaOnly"));
        Assert.Equal(["Hand"], CodeGeneration.Skipped(project, Named("main")));
        Assert.Equal(["Hand", "JavaOnly"], CodeGeneration.Skipped(project, Named("other")).Order());
    }

    [Fact]
    public void SkipCodegenRoundTripsAndChecksNames()
    {
        foreach (var yaml in new[] { "skipCodegen: true\n", "skipCodegen:\n  - java-stream\n  - main\n" })
        {
            var text = "struct: S\n" + yaml + "fields:\n  - a: u8\n";
            var definition = FormatStudio.Dsl.DslReader.Read(text, "S.yaml", new DiagnosticBag());
            Assert.Equal(text, FormatStudio.Dsl.DslWriter.Write(definition!).Replace("\r\n", "\n"));
        }

        var project = Project("name: p\nsources: [types/*.yaml]\n", ("S.yaml", "struct: S\nskipCodegen: [nope]\nfields:\n  - a: u8\n"));
        Assert.Contains(project.Diagnostics, d => d.Severity == Severity.Warning && d.Message.Contains("'nope'"));
        var old = CodeGeneration.Generate(project, Target("csharp", new JsonObject { ["exclude"] = new JsonArray("S") }));
        Assert.Contains(old.Diagnostics, d => d.Message.Contains("replaced by 'skipCodegen'"));
    }

    [Theory]
    [InlineData("struct: S\n# keep\nfields:\n  - a: u8\n", "struct: S\nskipCodegen:\n  - cs\n# keep\nfields:\n  - a: u8\n")]
    [InlineData("packet: P\nid: 1\ndoc: |\n  text\n\nfields: []\n", "packet: P\nid: 1\ndoc: |\n  text\nskipCodegen:\n  - cs\n\nfields: []\n")]
    [InlineData("struct: S\nskipCodegen: true # x\nfields: []\n", "struct: S\nskipCodegen:\n  - cs\nfields: []\n")]
    [InlineData("struct: S\nskipCodegen:\n- a\n- b\nfields: []\n", "struct: S\nskipCodegen:\n  - cs\nfields: []\n")]
    public void SetSkipCodegenKeepsTheRestOfTheText(string text, string expected)
    {
        var skip = new CodegenSkip(false, ["cs"]);
        Assert.Equal(expected, FormatStudio.Dsl.DslWriter.SetSkipCodegen(text, skip));
        Assert.Equal(expected.Replace("\n", "\r\n"), FormatStudio.Dsl.DslWriter.SetSkipCodegen(text.Replace("\n", "\r\n"), skip));
        var removed = FormatStudio.Dsl.DslWriter.SetSkipCodegen(expected, null);
        Assert.Null(FormatStudio.Dsl.DslReader.Read(removed, "S.yaml", new DiagnosticBag())!.SkipCodegen);
        Assert.Equal(CodegenSkip.Everywhere, FormatStudio.Dsl.DslReader.Read(FormatStudio.Dsl.DslWriter.SetSkipCodegen(text, CodegenSkip.Everywhere), "S.yaml", new DiagnosticBag())!.SkipCodegen);
    }

    [Fact]
    public void CheckedUnsignedRejectsMembersAboveTheSignedRange()
    {
        var project = Project("name: p\nsources: [types/*.yaml]\n", ("Big.yaml", "enum: Big\ntype: u8\nvalues:\n  low: 1\n  high: 200\n"));
        var output = CodeGeneration.Generate(project, Target("java-stream", JavaOptions("checked", "list")));
        Assert.Contains(output.Diagnostics, d => d.Severity == Severity.Error && d.Message.Contains("Big.high = 200 doesn't fit a byte"));
        Assert.Contains("high((byte) 200L)", CodeGeneration.Generate(project, Target("java-stream", JavaOptions("signed", "list"))).FileOf("Big")!.Content);
    }

    [Fact]
    public void ChoiceOptionsAreChecked()
    {
        var target = Target("java-stream", new JsonObject { ["unsigned"] = "bogus" });
        var output = CodeGeneration.Generate(FormatProject.InMemory([]), target);
        Assert.Contains(output.Diagnostics, d => d.Severity == Severity.Error && d.Message.Contains("unsigned"));
    }

    [Fact]
    public void GeneratedDispatchCallsTheVisitor()
    {
        var project = FormatProject.Load(TestPaths.JavaSample);
        var output = CodeGeneration.Generate(project, Target("csharp"));
        var assembly = GeneratedCodeVerifier.Compile(output, """
            using FormatStudio.Runtime;
            public struct NameVisitor : IFormatPacketVisitor {
              public string? Name;
              public void Visit<T>(ref T packet) where T : IFormatPacket<T> => Name = typeof(T).Name + ":" + T.PacketId;
            }
            public static class Harness {
              public static string? Run(uint id, byte[] data) {
                var reader = new FormatReader(data);
                var visitor = new NameVisitor();
                return global::Generated.Test.TestPackets.StatusServerbound.Dispatch(id, ref reader, ref visitor) ? visitor.Name : null;
              }
            }
            """, typeof(FormatReader).Assembly);
        var run = assembly.GetType("Harness")!.GetMethod("Run")!;
        Assert.Equal("StatusPing:1", run.Invoke(null, [1u, new byte[8]]));
        Assert.Null(run.Invoke(null, [99u, Array.Empty<byte>()]));
    }

    [Fact]
    public void GeneratedStreamDispatchCallsTheVisitor()
    {
        var project = FormatProject.Load(TestPaths.JavaSample);
        var output = CodeGeneration.Generate(project, Target("csharp-stream"));
        var assembly = GeneratedCodeVerifier.Compile(output, """
            using FormatStudio.Runtime;
            public struct NameVisitor : IFormatStreamPacketVisitor {
              public string? Name;
              public void Visit<T>(ref T packet) where T : IFormatStreamPacket<T> => Name = typeof(T).Name + ":" + T.PacketId;
            }
            public static class Harness {
              public static string? Run(uint id, byte[] data) {
                var reader = new FormatStreamReader(new global::System.IO.MemoryStream(data));
                var visitor = new NameVisitor();
                return global::Generated.Test.TestPackets.StatusServerbound.Dispatch(id, reader, ref visitor) ? visitor.Name : null;
              }
            }
            """, typeof(FormatReader).Assembly);
        var run = assembly.GetType("Harness")!.GetMethod("Run")!;
        Assert.Equal("StatusPing:1", run.Invoke(null, [1u, new byte[8]]));
        Assert.Null(run.Invoke(null, [99u, Array.Empty<byte>()]));
    }

    [Fact]
    public void GeneratedJavaRegistryReadsPackets()
    {
        var java = Java();
        var project = FormatProject.Load(TestPaths.JavaSample);
        var output = CodeGeneration.Generate(project, Target("java-stream"));
        Assert.False(output.Diagnostics.HasErrors, string.Join("\n", output.Diagnostics));
        var directory = TestPaths.NewTempDirectory();
        var classes = java.Compile(output, """
            import formatstudio.runtime.*;
            import generated.test.*;

            public final class Harness {
                public static void main(String[] args) throws Exception {
                    FormatPacket packet = TestPackets.StatusServerbound.read(1, new FormatReader(new byte[8]));
                    System.out.println(packet.getClass().getSimpleName() + ":" + packet.packetId() + ":" + TestPackets.StatusServerbound.nameOf(1));
                    System.out.println(TestPackets.StatusServerbound.read(99, new FormatReader(new byte[0])) == null);
                    System.out.println(TestPackets.HandshakingServerbound.nameOf(0) + ":" + TestPackets.LoginServerbound.nameOf(0));
                }
            }
            """, directory);
        Assert.Equal("StatusPing:1:StatusPing\ntrue\nHandshake:LoginStart\n", java.Run(classes, "Harness", ""));
    }

    [Fact]
    public void ProtocolsHaveRegistriesOfTheirOwn()
    {
        var project = FormatProject.Load(TestPaths.JavaSample);
        var output = CodeGeneration.Generate(project, Target("csharp"));
        Assert.DoesNotContain(output.Diagnostics, d => d.Message.Contains("share id"));
        var assembly = GeneratedCodeVerifier.Compile(output, """
            public static class Harness {
              public static string? Run(string protocol, uint id) => protocol switch {
                "HandshakingServerbound" => global::Generated.Test.TestPackets.HandshakingServerbound.NameOf(id),
                "LoginServerbound" => global::Generated.Test.TestPackets.LoginServerbound.NameOf(id),
                _ => global::Generated.Test.TestPackets.PlayClientbound.NameOf(id),
              };
            }
            """, typeof(FormatReader).Assembly);
        var run = assembly.GetType("Harness")!.GetMethod("Run")!;
        Assert.Equal("Handshake", run.Invoke(null, ["HandshakingServerbound", 0u]));
        Assert.Equal("LoginStart", run.Invoke(null, ["LoginServerbound", 0u]));
        Assert.Equal("Particle", run.Invoke(null, ["PlayClientbound", 0x27u]));
        Assert.Null(run.Invoke(null, ["PlayClientbound", 0u]));
    }

    [Fact]
    public void WithoutProtocolsOneRegistryDispatchesTheFirstOfSharedIds()
    {
        var project = FormatProject.Load(TestPaths.JavaSample);
        project.Settings.Protocols.Clear();
        var output = CodeGeneration.Generate(project, Target("csharp"));
        Assert.Contains(output.Diagnostics, d => d.Severity == Severity.Warning && d.Message.Contains("Handshake, LoginStart share id 0"));
        var registry = output.Files.Single(f => f.Path == "TestPackets.g.cs").Content;
        Assert.Contains("public static bool Dispatch<TVisitor>", registry);
        Assert.DoesNotContain("class StatusServerbound", registry);
    }

    [Fact]
    public void ClashingProtocolNamesAreReported()
    {
        var project = FormatProject.Load(TestPaths.JavaSample);
        project.Settings.Protocols.Add(new ProtocolDef { Name = "Slot", Groups = ["play"] });
        project.Settings.Protocols.Add(new ProtocolDef { Name = "TestPackets", Groups = ["play"] });
        var output = CodeGeneration.Generate(project, Target("java-stream"));
        Assert.Contains(output.Diagnostics, d => d.Severity == Severity.Error && d.Message.StartsWith("Protocol Slot:"));
        Assert.Contains(output.Diagnostics, d => d.Severity == Severity.Error && d.Message.StartsWith("Protocol TestPackets:"));
        Assert.Contains("public static final class PlayClientbound", output.Files.Single(f => f.Path.EndsWith("TestPackets.java")).Content);
    }

    [Fact]
    public void EveryGeneratorDescribesItsOptions()
    {
        foreach (var generator in CodeGenerators.BuiltIn.All)
        {
            Assert.NotEmpty(generator.Title);
            Assert.NotEmpty(generator.DefaultOutput);
            Assert.Equal(generator.Options.Count, generator.Options.Select(o => o.Key).Distinct().Count());
            var output = generator.Generate(FormatProject.InMemory([]), [], new HashSet<string>());
            Assert.False(output.Diagnostics.HasErrors);
        }
    }

    [Fact]
    public void UnknownOptionsAreReported()
    {
        var project = FormatProject.InMemory([]);
        var target = new CodegenTarget { Name = "t", Generator = "java-stream", Output = "out", Options = new JsonObject { ["namespace"] = "X" } };
        var output = CodeGeneration.Generate(project, target);
        Assert.Contains(output.Diagnostics, d => d.Severity == Severity.Warning && d.Message.Contains("unknown option 'namespace'"));
    }

    [Fact]
    public void GeneratedFilesKnowTheirType()
    {
        var project = FormatProject.Load(TestPaths.JavaSample);
        // The memory generators only take fixed layouts, which this sample isn't (see MemoryGeneratorTests); the documents of markdown are not per type.
        foreach (var generator in CodeGenerators.BuiltIn.All.Where(g => g is not (JavaMemoryGenerator or GlslGenerator or MarkdownGenerator)))
        {
            var output = CodeGeneration.Generate(project, CodeGeneration.DefaultTarget(generator));
            Assert.NotNull(output.FileOf("Slot"));
            Assert.Contains("Slot", output.FileOf("Slot")!.Content);
            Assert.Null(output.FileOf("NoSuchType"));
            Assert.All(output.Files, f => Assert.StartsWith(generator.Marker, f.Content));
        }
    }

    [Theory]
    [InlineData("generated/csharp", true)]
    [InlineData("out", true)]
    [InlineData("a/../b", true)]
    [InlineData("../elsewhere", false)]
    [InlineData("a/../..", false)]
    [InlineData(".", false)]
    [InlineData("", false)]
    [InlineData("/abs/path", false)]
    public void TargetsMustStayInsideTheProject(string output, bool valid)
    {
        var target = new CodegenTarget { Name = "t", Generator = "csharp", Output = output };
        var project = FormatProject.InMemory([]);
        if (valid) CodeGeneration.Check(project, target);
        else Assert.Throws<FormatDefinitionException>(() => CodeGeneration.Check(project, target));
    }

    [Fact]
    public void SavingTargetsOnlyChangesTheCodegenSection()
    {
        var directory = TestPaths.NewTempDirectory();
        var file = Path.Combine(directory, "p.fstudio.yaml");
        const string before = "# My project\r\nname: p\r\ndescription: >-\r\n  folded\r\n  text\r\ncodegen:\r\n- name: old\r\n  generator: csharp\r\n" +
                              "  output: out/old   # a comment\r\n\r\n# Where the types are\r\nsources: [types/*.yaml]\r\n";
        File.WriteAllText(file, before);
        var project = FormatProject.Load(directory);
        var java = new CodegenTarget { Name = "java", Generator = "java-stream", Output = "generated/java", Options = new JsonObject { ["package"] = "a.b" } };

        project.SaveCodegen([project.Settings.Codegen[0], java]);
        var text = File.ReadAllText(file);
        Assert.StartsWith("# My project\r\nname: p\r\ndescription: >-\r\n  folded\r\n  text\r\ncodegen:\r\n", text);
        Assert.EndsWith("\r\n\r\n# Where the types are\r\nsources: [types/*.yaml]\r\n", text);
        var reloaded = FormatProject.Load(directory);
        Assert.Equal(["old", "java"], reloaded.Settings.Codegen.Select(t => t.Name));
        Assert.Equal("a.b", reloaded.Settings.Codegen[1].Options["package"]!.ToString());
        Assert.Equal("folded text", reloaded.Settings.Description);

        reloaded.SaveCodegen([]);
        Assert.Equal("# My project\r\nname: p\r\ndescription: >-\r\n  folded\r\n  text\r\n\r\n# Where the types are\r\nsources: [types/*.yaml]\r\n", File.ReadAllText(file));
        FormatProject.Load(directory).SaveCodegen([java]);
        Assert.EndsWith("sources: [types/*.yaml]\r\ncodegen:\r\n  - name: java\r\n    generator: java-stream\r\n    output: generated/java\r\n    options:\r\n      package: a.b\r\n",
            File.ReadAllText(file));
        Assert.Equal("java", FormatProject.Load(directory).Settings.Codegen.Single().Name);
    }

    [Fact]
    public void SavingTargetsChecksThem()
    {
        var directory = TestPaths.NewTempDirectory();
        File.WriteAllText(Path.Combine(directory, "p.fstudio.yaml"), "name: p\n");
        var project = FormatProject.Load(directory);
        var target = new CodegenTarget { Name = "a", Generator = "csharp", Output = "out" };
        Assert.Throws<FormatDefinitionException>(() => project.SaveCodegen([target, target]));
        Assert.Throws<FormatDefinitionException>(() => project.SaveCodegen([new CodegenTarget { Name = "a", Generator = "cobol", Output = "out" }]));
        Assert.Throws<FormatDefinitionException>(() => project.SaveCodegen([new CodegenTarget { Name = "a", Generator = "csharp", Output = "../out" }]));
        Assert.Equal("name: p\n", File.ReadAllText(Path.Combine(directory, "p.fstudio.yaml")));
    }

    [Fact]
    public void NbtWithoutFlavorIsAnError()
    {
        var project = Project("name: p\nsources: [types/*.yaml]\n", ("A.yaml", "struct: A\nfields:\n  - tag: nbt\n  - other: {nbt: java}\n"));
        Assert.Single(project.Diagnostics, d => d.Severity == Severity.Error && d.Message.Contains("NBT without a flavor"));
    }

    [Fact]
    public void WriteOnlyTouchesGeneratedFiles()
    {
        var directory = TestPaths.NewTempDirectory();
        File.WriteAllText(Path.Combine(directory, "p.fstudio.yaml"), "name: p\nsources: [types/*.yaml]\n");
        Directory.CreateDirectory(Path.Combine(directory, "types"));
        File.WriteAllText(Path.Combine(directory, "types", "A.yaml"), "struct: A\nfields:\n  - x: u8\n");
        File.WriteAllText(Path.Combine(directory, "types", "B.yaml"), "struct: B\nfields:\n  - x: u8\n");
        var project = FormatProject.Load(directory);
        var target = new CodegenTarget { Name = "cs", Generator = "csharp", Output = "out" };

        var first = CodeGeneration.Write(project, target, CodeGeneration.Generate(project, target));
        Assert.Equal(2, first.Written.Count);

        var handWritten = Path.Combine(directory, "out", "Types", "B.g.cs");
        File.WriteAllText(handWritten, "// written by hand\n");
        var manual = Path.Combine(directory, "out", "Notes.txt");
        File.WriteAllText(manual, "keep");
        project.Remove("A");
        var second = CodeGeneration.Write(project, target, CodeGeneration.Generate(project, target));
        Assert.Equal([handWritten], second.Refused);
        Assert.Single(second.Deleted);
        Assert.False(File.Exists(Path.Combine(directory, "out", "Types", "A.g.cs")));
        Assert.Equal("// written by hand\n", File.ReadAllText(handWritten));
        Assert.True(File.Exists(manual));

        var outside = new CodegenTarget { Name = "cs", Generator = "csharp", Output = "../elsewhere" };
        Assert.Throws<FormatDefinitionException>(() => CodeGeneration.Write(project, outside, CodeGeneration.Generate(project, outside)));
    }
}
