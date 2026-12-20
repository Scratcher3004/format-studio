using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using FormatStudio.Codegen;
using FormatStudio.Codegen.C;
using FormatStudio.Model;
using FormatStudio.Projects;
using FormatStudio.Testing;

namespace FormatStudio.Tests;

/// <summary>
/// The C generator and its runtime. The simulator checks the generated code of every project in <see cref="CodegenTests"/>;
/// these tests are about what is particular to C: recursive types behind pointers, the options, failures that the reader
/// and writer keep instead of throwing, the packet registry, and the runtime's own functions. All are skipped without a C
/// compiler (FORMAT_STUDIO_CC, CC, or cc, gcc or clang on the PATH).
/// </summary>
public class CGeneratorTests
{
    private static CToolchain Compiler()
    {
        var c = CToolchain.Find();
        if (c == null) Assert.Skip(CToolchain.Missing);
        return c;
    }

    private static FormatProject Project(string settings, params (string File, string Text)[] types)
    {
        var directory = TestPaths.NewTempDirectory();
        File.WriteAllText(Path.Combine(directory, "p.fstudio.yaml"), settings);
        Directory.CreateDirectory(Path.Combine(directory, "types"));
        foreach (var (file, text) in types) File.WriteAllText(Path.Combine(directory, "types", file), text);
        return FormatProject.Load(directory);
    }

    private static CodegenTarget Target(JsonObject? options = null) =>
        new() { Name = "c", Generator = "c", Output = "generated", Options = options ?? [] };

    private static GeneratedOutput Generate(FormatProject project, JsonObject? options = null)
    {
        Assert.False(project.Diagnostics.HasErrors, string.Join("\n", project.Diagnostics));
        var output = CodeGeneration.Generate(project, Target(options));
        Assert.False(output.Diagnostics.HasErrors, string.Join("\n", output.Diagnostics));
        return output;
    }

    /// <summary>Builds the generated code with a <c>main</c> of the test, runs it and returns what it prints.</summary>
    private static string Run(GeneratedOutput output, string main)
    {
        var c = Compiler();
        var directory = Path.Combine(Path.GetTempPath(), "format-studio-ctest-" + Guid.NewGuid().ToString("N"));
        try
        {
            return c.Run(c.Build(output, [new GeneratedFile("main.c", main)], directory), "").Replace("\r\n", "\n");
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    // ------------------------------------------------------------------ not supported yet

    /// <summary>The 24 and 40 bit integers aren't implemented by the C generator: the definitions that use them are reported, the others are generated.</summary>
    [Theory]
    [InlineData("  - a: u24\n", "u24")]
    [InlineData("  - a: i40be\n", "i40")]
    [InlineData("  - a: u40[2]\n", "u40")]
    [InlineData("  - {name: a, type: {string: utf8, length: u24}}\n", "u24")]
    [InlineData("  - a: Wide\n", "u24")]
    [InlineData("  - a: Packed\n", "i40")]
    [InlineData("  - {name: a, type: {fixed: i24, fraction: 4}}\n", "i24")]
    public void OddWidthIntegersAreReportedAsNotSupported(string fields, string kind)
    {
        var project = Project("name: p\nsources: [types/*.yaml]\n",
            ("Wide.yaml", "enum: Wide\ntype: u24\nvalues:\n  a: 1\n"),
            ("Packed.yaml", "bitfield: Packed\ntype: i40\nfields:\n  - {name: x, bits: 8}\n"),
            ("Fine.yaml", "struct: Fine\nfields:\n  - a: u16\n  - b: i32\n"),
            ("A.yaml", "struct: A\nfields:\n" + fields));
        Assert.False(project.Diagnostics.HasErrors, string.Join("\n", project.Diagnostics));
        var output = CodeGeneration.Generate(project, Target());
        var errors = output.Diagnostics.Where(d => d.Severity == Severity.Error).Select(d => d.Message).ToList();
        Assert.Contains(errors, message => message.Contains(kind + " is not supported by the c generator yet", StringComparison.Ordinal));
        Assert.NotNull(output.FileOf("Fine"));
    }

    /// <summary><c>min</c>, <c>max</c> and <c>bitlen</c> aren't implemented by the C generator: the definitions that use them are reported, the others are generated.</summary>
    [Theory]
    [InlineData("  - {name: b, type: u8, computed: \"min(a, 3)\"}\n", "min() is not supported by the c generator yet")]
    [InlineData("  - {name: b, type: u8, computed: \"max(a, 3, 4)\"}\n", "max() is not supported by the c generator yet")]
    [InlineData("  - {name: b, type: u8, computed: \"bitlen(a)\"}\n", "bitlen() is not supported by the c generator yet")]
    [InlineData("  - {name: items, type: \"u8[min(a, 3)]\"}\n", "min() is not supported by the c generator yet")]
    [InlineData("  - {name: b, type: u8, if: \"bitlen(a) > 2\"}\n", "bitlen() is not supported by the c generator yet")]
    public void ExpressionFunctionsAreReportedAsNotSupported(string fields, string message)
    {
        var project = Project("name: p\nsources: [types/*.yaml]\n",
            ("Fine.yaml", "struct: Fine\nfields:\n  - a: u16\n  - b: i32\n"),
            ("A.yaml", "struct: A\nfields:\n  - a: u8\n" + fields));
        Assert.False(project.Diagnostics.HasErrors, string.Join("\n", project.Diagnostics));
        var output = CodeGeneration.Generate(project, Target());
        Assert.Contains(output.Diagnostics, d => d.Severity == Severity.Error && d.Message.Contains(message, StringComparison.Ordinal));
        Assert.NotNull(output.FileOf("Fine"));
    }

    /// <summary><c>align</c> isn't implemented by the C generator: the structs with align fields are reported (once per struct), the others are generated.</summary>
    [Fact]
    public void AlignIsReportedAsNotSupported()
    {
        var project = Project("name: p\nsources: [types/*.yaml]\n",
            ("Fine.yaml", "struct: Fine\nfields:\n  - a: u16\n  - b: i32\n"),
            ("Padded.yaml", "struct: Padded\nfields:\n  - a: u8\n  - {name: pad, type: {align: 4}}\n  - b: u8\n"));
        Assert.False(project.Diagnostics.HasErrors, string.Join("\n", project.Diagnostics));
        var output = CodeGeneration.Generate(project, Target());
        Assert.Contains(output.Diagnostics, d => d.Severity == Severity.Error && d.Message.Contains("align is not supported by the c generator yet", StringComparison.Ordinal));
        Assert.NotNull(output.FileOf("Fine"));
    }

    /// <summary><c>sizeof</c>, <c>crc32</c> and <c>verify: strict</c> aren't implemented by the C generator: the structs that use them are reported, the others are generated.</summary>
    [Theory]
    [InlineData("  - {name: size, type: u32, computed: \"sizeof(a)\"}\n", "sizeof() and crc32() is not supported by the c generator yet")]
    [InlineData("  - {name: crc, type: u32, computed: \"crc32(a)\"}\n", "sizeof() and crc32() is not supported by the c generator yet")]
    [InlineData("  - {name: size, type: u32, computed: \"sizeof(a) + 1\", verify: strict}\n", "sizeof() and crc32() is not supported by the c generator yet")]
    public void SizeAndChecksumAreReportedAsNotSupported(string fields, string message)
    {
        var project = Project("name: p\nsources: [types/*.yaml]\n",
            ("Fine.yaml", "struct: Fine\nfields:\n  - a: u16\n  - b: i32\n"),
            ("Summed.yaml", "struct: Summed\nfields:\n  - a: u8\n" + fields));
        Assert.False(project.Diagnostics.HasErrors, string.Join("\n", project.Diagnostics));
        var output = CodeGeneration.Generate(project, Target());
        Assert.Contains(output.Diagnostics, d => d.Severity == Severity.Error && d.Message.Contains(message, StringComparison.Ordinal));
        Assert.NotNull(output.FileOf("Fine"));
    }

    /// <summary>A computed field with <c>verify: warn</c> and no <c>sizeof</c> or <c>crc32</c> needs nothing from the generated code.</summary>
    [Fact]
    public void VerifyWarnNeedsNothingFromTheGeneratedCode()
    {
        var project = Project("name: p\nsources: [types/*.yaml]\n",
            ("Warned.yaml", "struct: Warned\nfields:\n  - a: u8\n  - {name: b, type: u8, computed: \"a + 1\", verify: warn}\n"));
        Assert.False(project.Diagnostics.HasErrors, string.Join("\n", project.Diagnostics));
        Assert.NotNull(CodeGeneration.Generate(project, Target()).FileOf("Warned"));
    }

    [Fact]
    public void ProjectsWithoutOddWidthIntegersAreUnaffected()
    {
        var output = Generate(CodegenTests.KitchenSink());
        Assert.NotNull(output.FileOf("Entry"));
    }

    // ------------------------------------------------------------------ damaged data

    /// <summary>
    /// Encoded values with bytes flipped, cut off or replaced by noise go through every generated reader: each either reads
    /// or fails with the reader's error, and neither the reader nor the writer may crash (run this with
    /// <c>FORMAT_STUDIO_CFLAGS=-fsanitize=address,undefined</c> to find out about memory errors).
    /// </summary>
    [Fact]
    public void ReadersSurviveDamagedData()
    {
        var project = CodegenTests.KitchenSink();
        var output = Generate(project, new JsonObject { ["validateRanges"] = true, ["validateEnums"] = true });
        var types = GeneratedCodeVerifier.StandaloneTypes(project).Select(t => t.Name).Where(t => output.FileOf(t) != null).ToList();
        var codec = new FormatStudio.Simulation.Codec(project);
        var random = new Random(5);
        var input = new StringBuilder();
        var lines = 0;
        foreach (var type in types)
        {
            for (var i = 0; i < 25; i++)
            {
                var value = new FormatStudio.Simulation.RandomValues(project, FormatStudio.Simulation.Simulator.FuzzSeed(3, type, i)).Generate(new FormatStudio.Model.NamedRef(type));
                var encoded = codec.Encode(new FormatStudio.Model.NamedRef(type), value);
                if (!encoded.Success) continue;
                for (var m = 0; m < 12; m++)
                {
                    var bytes = (byte[])encoded.Bytes.Clone();
                    switch (m % 4)
                    {
                        case 0 when bytes.Length > 0:
                            bytes = bytes[..random.Next(bytes.Length)];
                            break;
                        case 1 when bytes.Length > 0:
                            for (var k = 0; k < 3; k++) bytes[random.Next(bytes.Length)] ^= (byte)(1 << random.Next(8));
                            break;
                        case 2 when bytes.Length > 0:
                            bytes[random.Next(bytes.Length)] = (byte)random.Next(256);
                            break;
                        case 3:
                            bytes = new byte[random.Next(0, 40)];
                            random.NextBytes(bytes);
                            break;
                    }

                    input.Append(CultureInfo.InvariantCulture, $"{type} {Convert.ToHexString(bytes)}\n");
                    lines++;
                }
            }
        }

        var main = new StringBuilder("""
            #include <stdio.h>
            #include <stdlib.h>
            #include <string.h>

            """);
        foreach (var type in types) main.Append($"#include \"{type}.h\"\n");
        main.Append("""

            int main(void)
            {
                char *line = malloc(1 << 20);
                long ok = 0, failed = 0;
                while (fgets(line, 1 << 20, stdin) != NULL)
                {
                    char *space = strchr(line, ' ');
                    *space = 0;
                    const char *hex = space + 1;
                    size_t size = strcspn(hex, "\n") / 2;
                    uint8_t *data = malloc(size + 1);
                    for (size_t i = 0; i < size; i++)
                    {
                        char pair[3] = { hex[2 * i], hex[2 * i + 1], 0 };
                        data[i] = (uint8_t)strtoul(pair, NULL, 16);
                    }

                    fs_arena arena;
                    fs_arena_init(&arena);
                    fs_reader reader;
                    fs_reader_init(&reader, data, size, &arena);
                    fs_writer writer;
                    fs_writer_init(&writer);

            """);
        foreach (var type in types)
        {
            main.Append($$"""
                        if (strcmp(line, "{{type}}") == 0)
                        {
                            {{type}} value = {{type}}_read(&reader);
                            if (!fs_reader_failed(&reader)) {{type}}_write(&writer, &value);
                        }
                        else

                """);
        }

        main.Append("""
                        abort();
                    if (fs_reader_failed(&reader)) failed++; else ok++;
                    fs_writer_free(&writer);
                    fs_arena_free(&arena);
                    free(data);
                }

                free(line);
                printf("%ld %ld\n", ok, failed);
                return 0;
            }
            """);

        var c = Compiler();
        var directory = Path.Combine(Path.GetTempPath(), "format-studio-ctest-" + Guid.NewGuid().ToString("N"));
        try
        {
            var result = c.Run(c.Build(output, [new GeneratedFile("main.c", main.ToString())], directory), input.ToString()).Trim().Split(' ');
            var (ok, failed) = (long.Parse(result[0], CultureInfo.InvariantCulture), long.Parse(result[1], CultureInfo.InvariantCulture));
            Assert.Equal(lines, ok + failed);
            // Damage is mostly noticed, and some of it isn't: both happen.
            Assert.True(ok > 0 && failed > ok / 4, $"{ok} read, {failed} failed");
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    // ------------------------------------------------------------------ recursion

    private static FormatProject Recursive() => Project("name: p\ndefaults:\n  endian: big\n  length: u8\nsources: [types/*.yaml]\n",
        // A variant whose case is its own type: the member is a pointer.
        ("Expr.yaml", "variant: Expr\ntag: u8\ncases:\n  - {name: num, tag: 1, type: i32}\n  - {name: neg, tag: 2, type: Expr}\n  - {name: add, tag: 3, type: Pair}\n  - {name: nothing, tag: 4}\n"),
        ("Pair.yaml", "struct: Pair\nfields:\n  - left: Expr\n  - right: Expr\n"),
        // Through an optional, an array and a conditional field.
        ("Node.yaml", "struct: Node\nfields:\n  - value: u8\n  - next: Node?\n  - children: Node[]\n  - hasSide: bool\n  - {name: side, type: Node, if: hasSide}\n"),
        ("Holder.yaml", "struct: Holder\nfields:\n  - first: Node\n  - expr: Expr\n  - object: Obj\n"),
        // Through a map, whose values are only pointed to.
        ("Obj.yaml", "struct: Obj\nfields:\n  - members: {map: {key: string, value: Obj}}\n  - tag: u8\n"));

    [Fact]
    public void RecursiveTypesMatchTheSimulator()
    {
        CodegenTests.AssertMatchesSimulator(Recursive(), "c", 60);
    }

    [Fact]
    public void TypesThatContainThemselvesAreReachedThroughPointers()
    {
        var output = Generate(Recursive());
        var expr = output.Files.Single(f => f.Path == "Expr.h").Content;
        Assert.Contains("Expr *neg;", expr);
        var node = output.Files.Single(f => f.Path == "Node.h").Content;
        Assert.Contains("Node *next;", node);
        Assert.Contains("Node_array children;", node);
        Assert.Contains("Node *side;", node);
        Assert.Contains("fs_string_Obj_map members;", output.Files.Single(f => f.Path == "Obj.h").Content);
        // Types that are only pointed to are declared, not included, so that headers can include each other.
        Assert.DoesNotContain("#include \"Node.h\"", node);
    }

    // ------------------------------------------------------------------ options

    [Fact]
    public void PrefixAndRuntimeFolderMatchTheSimulator()
    {
        var options = new JsonObject { ["prefix"] = "proto_", ["runtimeFolder"] = "runtime", ["registry"] = "TestPackets" };
        var project = FormatProject.Load(TestPaths.JavaSample);
        CodegenTests.AssertMatchesSimulator(project, "c", 10, options);

        var output = Generate(project, options);
        Assert.Contains(output.Files, f => f.Path == "runtime/formatstudio.h");
        Assert.Contains(output.Files, f => f.Path == "runtime/formatstudio.c");
        Assert.Contains("#include \"runtime/formatstudio.h\"", output.Files.Single(f => f.Path == "proto_Handshake.h").Content);
        Assert.Contains("proto_Handshake proto_Handshake_read(fs_reader *reader);", output.Files.Single(f => f.Path == "proto_Handshake.h").Content);
        Assert.Contains(output.Files, f => f.Path == "TestPackets.h" || f.Path == "proto_TestPackets.h");
    }

    [Fact]
    public void TheRuntimeCanBeLeftOut()
    {
        var output = Generate(Recursive(), new JsonObject { ["includeRuntime"] = false });
        Assert.DoesNotContain(output.Files, f => f.Path.StartsWith("formatstudio", StringComparison.Ordinal));
        Assert.All(output.Files, f => Assert.StartsWith(CGenerator.FileMarker, f.Content));
    }

    // ------------------------------------------------------------------ failures

    private static FormatProject Checked() => Project("name: p\ndefaults:\n  endian: big\n  length: u8\nsources: [types/*.yaml]\n",
        ("Color.yaml", "enum: Color\ntype: u8\nvalues:\n  red: 1\n  green: 2\n"),
        ("Open.yaml", "enum: Open\ntype: u8\nallowUnknown: true\nvalues:\n  a: 1\n"),
        ("Shape.yaml", "variant: Shape\ntag: u8\ncases:\n  - {name: dot, tag: 1}\n  - {name: size, tag: 2, type: u8}\n"),
        ("Named.yaml", "variant: Named\ntag: string\ncases:\n  - {name: a, tag: alpha, type: u8}\n  - {name: b, tag: beta}\n"),
        ("Rec.yaml", "struct: Rec\nfields:\n  - {name: magic, type: u8, const: 0x7f}\n  - {name: level, type: u8, min: 2, max: 9}\n  - color: Color\n  - open: Open\n" +
                     "  - shape: Shape\n  - named: Named\n  - {name: items, type: \"u8[]\", maxItems: 3}\n  - {name: note, type: {string: utf8, max: 4}}\n" +
                     "  - {name: raw, type: {sized: u8, length: u8}}\n  - {name: count, type: u8}\n  - {name: maybe, type: u8, if: \"count > 1\"}\n"));

    private const string Reads = """
        #include <stdio.h>
        #include "Rec.h"
        #include "Named.h"

        static void print_hex(const uint8_t *data, size_t size) { for (size_t i = 0; i < size; i++) printf("%02x", data[i]); }

        static void read(const char *name, const uint8_t *data, size_t size)
        {
            fs_arena arena;
            fs_arena_init(&arena);
            fs_reader reader;
            fs_reader_init(&reader, data, size, &arena);
            Rec value = Rec_read(&reader);
            if (fs_reader_failed(&reader)) printf("%s: %s\n", name, reader.error.message);
            else
            {
                fs_writer writer;
                fs_writer_init(&writer);
                Rec_write(&writer, &value);
                printf("%s: ok ", name);
                if (fs_writer_failed(&writer)) printf("%s", writer.error.message); else print_hex(writer.data, writer.size);
                printf("\n");
                fs_writer_free(&writer);
            }

            fs_arena_free(&arena);
        }

        #define READ(name, ...) do { static const uint8_t bytes[] = { __VA_ARGS__ }; read(name, bytes, sizeof bytes); } while (0)

        int main(void)
        {
            // magic level color open shape(kind[,size]) named(len+text, then u8 for alpha) items(count..) note(len+text) raw(len..) count [maybe]
            READ("good", 0x7f, 0x03, 0x01, 0x07, 0x02, 0x09, 0x05, 'a','l','p','h','a', 0x2a, 0x02, 0x0a, 0x0b, 0x02, 'h','i', 0x01, 0xee, 0x02, 0x63);
            READ("const", 0x7e, 0x03);
            READ("range", 0x7f, 0x0a);
            READ("enum", 0x7f, 0x03, 0x09);
            READ("unknown-ok", 0x7f, 0x03, 0x01, 0x09, 0x01, 0x04, 'b','e','t','a', 0x00, 0x00, 0x01, 0xee, 0x00);
            READ("shape", 0x7f, 0x03, 0x01, 0x00, 0x09);
            READ("tag", 0x7f, 0x03, 0x01, 0x00, 0x01, 0x05, 'g','a','m','m','a');
            READ("items", 0x7f, 0x03, 0x01, 0x00, 0x01, 0x04, 'b','e','t','a', 0x04);
            READ("count", 0x7f, 0x03, 0x01, 0x00, 0x01, 0x04, 'b','e','t','a', 0x00, 0xff);
            READ("text", 0x7f, 0x03, 0x01, 0x00, 0x01, 0x04, 'b','e','t','a', 0x00, 0x05, 'a','b','c','d','e');
            READ("short", 0x7f, 0x03, 0x01);
            READ("bad-utf8", 0x7f, 0x03, 0x01, 0x00, 0x01, 0x04, 'b','e','t','a', 0x00, 0x02, 0xc3, 0x28);
            return 0;
        }
        """;

    [Fact]
    public void ReadersKeepTheFirstFailure()
    {
        var output = Generate(Checked(), new JsonObject { ["validateRanges"] = true, ["validateEnums"] = true });
        var lines = Run(output, Reads).Split('\n', StringSplitOptions.RemoveEmptyEntries).ToDictionary(l => l[..l.IndexOf(':')], l => l[(l.IndexOf(':') + 2)..]);

        Assert.Equal("ok 7f030107020905616c7068612a020a0b02686901ee0263", lines["good"]);
        Assert.Equal("Rec.magic must be 127", lines["const"]);
        Assert.Equal("Rec.level is out of range", lines["range"]);
        Assert.Equal("Unknown Color value 9", lines["enum"]);
        Assert.StartsWith("ok ", lines["unknown-ok"]);
        Assert.Equal("Unknown Shape tag 9", lines["shape"]);
        Assert.Equal("Unknown Named tag 'gamma'", lines["tag"]);
        Assert.Equal("Count 4 exceeds the maximum of 3 at offset 11", lines["items"]);
        Assert.Equal("Count 255 exceeds the maximum of 12 at offset 12", lines["count"]);
        Assert.Equal("note has 5 characters, more than 4", lines["text"]);
        Assert.Equal("Needs 1 bytes at offset 3, 0 remaining", lines["short"]);
        Assert.Equal("Invalid UTF-8 in the string at offset 12", lines["bad-utf8"]);
    }

    [Fact]
    public void WritersKeepTheFirstFailure()
    {
        var project = Project("name: p\ndefaults:\n  endian: big\n  length: u8\nsources: [types/*.yaml]\n",
            ("W.yaml", "struct: W\nfields:\n  - {name: fixed, type: \"u8[2]\"}\n  - flag: bool\n  - {name: extra, type: u8, if: flag}\n" +
                       "  - {name: name, type: {string: ascii, length: 4, pad: terminated}}\n  - {name: text, type: {string: ascii, length: u8}}\n"));
        var output = Generate(project);
        var text = Run(output, """
            #include <stdio.h>
            #include "W.h"

            static void write(const char *name, W *value, fs_writer *writer)
            {
                W_write(writer, value);
                printf("%s: ", name);
                if (fs_writer_failed(writer)) printf("%s", writer->error.message);
                else for (size_t i = 0; i < writer->size; i++) printf("%02x", writer->data[i]);
                printf("\n");
            }

            int main(void)
            {
                static uint8_t one[1] = { 1 };
                static uint8_t two[2] = { 1, 2 };
                static uint8_t extra = 9;
                fs_writer writer;

                W good = { { two, 2 }, true, &extra, { "ab", 2 }, { "hi", 2 } };
                fs_writer_init(&writer);
                write("good", &good, &writer);
                fs_writer_free(&writer);

                W few = good;
                few.fixed.items = one;
                few.fixed.length = 1;
                fs_writer_init(&writer);
                write("fixed", &few, &writer);
                fs_writer_free(&writer);

                W missing = good;
                missing.extra = NULL;
                fs_writer_init(&writer);
                write("missing", &missing, &writer);
                fs_writer_free(&writer);

                W wide = good;
                wide.text = (fs_string){ "\303\251", 2 };
                fs_writer_init(&writer);
                write("ascii", &wide, &writer);
                fs_writer_free(&writer);

                W small = good;
                uint8_t buffer[4];
                fs_writer_init_buffer(&writer, buffer, sizeof buffer);
                write("full", &small, &writer);
                return 0;
            }
            """);
        Assert.Equal("good: 0102010961620000026869", text.Split('\n')[0]);
        Assert.Contains("fixed: fixed must have exactly 2 elements", text);
        Assert.Contains("missing: W.extra is required when flag", text);
        Assert.Contains("ascii: U+00E9 can't be written as ASCII", text);
        Assert.Contains("full: The buffer of 4 bytes is full", text);
    }

    // ------------------------------------------------------------------ registry

    [Fact]
    public void TheRegistryCallsTheVisitorOfAPacket()
    {
        var project = Project("name: p\ndefaults:\n  endian: big\nprotocols:\n  - name: Play\n    groups: [play]\nsources: [types/*.yaml]\n",
            ("Ping.yaml", "packet: Ping\nid: 1\ngroups: [play]\nfields:\n  - time: u16\n"),
            ("Quit.yaml", "packet: Quit\nid: 7\ngroups: [play]\nfields: []\n"));
        var output = Generate(project);
        Assert.Contains("#define Packets_Play_FOR_EACH(X)", output.Files.Single(f => f.Path == "Packets.h").Content);
        var text = Run(output, """
            #include <stdio.h>
            #include "Packets.h"

            typedef struct { int pings; int quits; unsigned time; } seen;

            static void on_ping(void *context, Ping *packet) { seen *s = context; s->pings++; s->time = packet->time; }
            static void on_quit(void *context, Quit *packet) { (void)packet; ((seen *)context)->quits++; }

            int main(void)
            {
                seen s = { 0, 0, 0 };
                Packets_Play_visitor visitor = { &s, on_ping, on_quit };
                fs_arena arena;
                fs_arena_init(&arena);
                const uint8_t ping[] = { 0x01, 0x02 };
                const uint8_t nothing[] = { 0 };
                fs_reader reader;
                fs_reader_init(&reader, ping, sizeof ping, &arena);
                printf("%d ", Packets_Play_dispatch(1, &reader, &visitor));
                fs_reader_init(&reader, nothing, 0, &arena);
                printf("%d ", Packets_Play_dispatch(7, &reader, &visitor));
                fs_reader_init(&reader, nothing, 0, &arena);
                printf("%d ", Packets_Play_dispatch(3, &reader, &visitor));
                fs_reader_init(&reader, nothing, 1, &arena);
                printf("%d ", Packets_Play_dispatch(1, &reader, &visitor));
                printf("%d\n", fs_reader_failed(&reader));
                printf("%d %d %u %s %s %zu %u,%u\n", s.pings, s.quits, s.time, Packets_Play_name_of(7), Packets_Play_name_of(2) == NULL ? "none" : "?",
                       Packets_Play_id_count, Packets_Play_ids[0], Packets_Play_ids[1]);
                fs_arena_free(&arena);
                return 0;
            }
            """);
        Assert.Equal("1 1 0 1 1\n1 1 258 Quit none 2 1,7\n", text);
    }

    [Fact]
    public void RegistriesOfTextIdsDispatchStrings()
    {
        var project = Project("name: p\ndefaults:\n  endian: big\nsources: [types/*.yaml]\n",
            ("Chat.yaml", "packet: Chat\nid: \"mod:chat\"\nfields:\n  - text: {string: utf8, length: u8}\n"),
            ("Quit.yaml", "packet: Quit\nid: \"mod:quit\"\nfields:\n  - code: u8\n"));
        var output = Generate(project);
        Assert.Contains("#define Chat_ID \"mod:chat\"", output.FileOf("Chat")!.Content);
        var text = Run(output, """
            #include <stdio.h>
            #include "Packets.h"

            static void on_chat(void *context, Chat *packet) { printf("chat %.*s\n", (int)packet->text.length, packet->text.data); (void)context; }

            int main(void)
            {
                Packets_visitor visitor = { NULL, on_chat, NULL };
                fs_arena arena;
                fs_arena_init(&arena);
                const uint8_t bytes[] = { 2, 'h', 'i' };
                fs_reader reader;
                fs_reader_init(&reader, bytes, sizeof bytes, &arena);
                printf("%d\n", Packets_dispatch("mod:chat", &reader, &visitor));
                printf("%d %s %s\n", Packets_dispatch("mod:other", &reader, &visitor), Packets_name_of("mod:quit"), Packets_ids[1]);
                fs_arena_free(&arena);
                return 0;
            }
            """);
        Assert.Equal("chat hi\n1\n0 Quit mod:quit\n", text);
    }

    [Fact]
    public void NumbersAndTextAreWrittenAsC()
    {
        var project = Project("name: p\ndefaults:\n  endian: little\nsources: [types/*.yaml]\n",
            ("Signed.yaml", "enum: Signed\ntype: i8\nvalues:\n  low: -128\n  zero: 0\n  high: 127\n"),
            ("Big.yaml", "enum: Big\ntype: u64\nvalues:\n  one: 1\n  most: 9223372036854775807\n"),
            ("Wide.yaml", "enum: Wide\ntype: i64\nvalues:\n  least: -9223372036854775808\n  top: 9223372036854775807\n"),
            // A comment that ends the comment, and strings with characters a C literal escapes.
            ("Odd.yaml", "struct: Odd\ndoc: \"Ends a comment */ here\"\nfields:\n" +
                         "  - {name: s, type: Signed, const: low}\n  - {name: b, type: Big, const: most}\n  - {name: w, type: Wide, const: least}\n" +
                         "  - {name: label, type: string, const: \"a\\\"b\\\\c?\\u00e9\"}\n  - {name: big, type: u64, const: 18446744073709551615}\n" +
                         "  - {name: small, type: i64, const: -9223372036854775808}\n  - {name: ratio, type: f64, const: 2}\n" +
                         "  - {name: half, type: f32, const: 0.1}\n  - {name: n, type: u8, min: 0, max: 200}\n"));
        CodegenTests.AssertMatchesSimulator(project, "c", 20);
        var output = Generate(project, new JsonObject { ["validateRanges"] = true });
        Assert.DoesNotContain("comment */ here", output.Files.Single(f => f.Path == "Odd.h").Content);
        Assert.Contains("Ends a comment * / here", output.Files.Single(f => f.Path == "Odd.h").Content);
        Assert.Contains(@"a\""b\\c\?\303\251", output.Files.Single(f => f.Path == "Odd.c").Content);
        Assert.Equal(2, output.FilesOf("Odd").Count);
        Assert.StartsWith("// Odd.h\n", output.CodeOf("Odd"));
    }

    // ------------------------------------------------------------------ bindings

    [Fact]
    public void BoundTypesAreUsedInsteadOfGeneratedOnes()
    {
        var directory = TestPaths.NewTempDirectory();
        File.WriteAllText(Path.Combine(directory, "p.fstudio.yaml"), "name: p\ndefaults:\n  endian: big\n  length: u8\nsources: [types/*.yaml, bind/*.yaml]\n");
        Directory.CreateDirectory(Path.Combine(directory, "types"));
        Directory.CreateDirectory(Path.Combine(directory, "bind", "c"));
        File.WriteAllText(Path.Combine(directory, "types", "Point.yaml"), "struct: Point\nfields:\n  - x: f64\n  - y: f64\n");
        File.WriteAllText(Path.Combine(directory, "types", "Move.yaml"), "struct: Move\nfields:\n  - at: Point\n  - path: Point[]\n  - other: Point?\n");
        File.WriteAllText(Path.Combine(directory, "bind", "Point.yaml"), """
            bind: Point
            codegen:
              c:
                type: my_point
                read: 'my_point_read({{reader}})'
                write: 'my_point_write({{writer}}, &({{value}}))'
                files: [c/my_point.h, c/my_point.c]
            """);
        File.WriteAllText(Path.Combine(directory, "bind", "c", "my_point.h"), """
            #ifndef MY_POINT_H
            #define MY_POINT_H
            #include "{{runtime}}"
            typedef struct { double x; double y; } my_point;
            my_point my_point_read(fs_reader *reader);
            void my_point_write(fs_writer *writer, const my_point *value);
            #endif
            """);
        File.WriteAllText(Path.Combine(directory, "bind", "c", "my_point.c"), """
            #include "my_point.h"
            my_point my_point_read(fs_reader *reader)
            {
                my_point point;
                point.x = fs_read_f64be(reader);
                point.y = fs_read_f64be(reader);
                return point;
            }

            void my_point_write(fs_writer *writer, const my_point *value)
            {
                fs_write_f64be(writer, value->x);
                fs_write_f64be(writer, value->y);
            }
            """);
        var project = FormatProject.Load(directory);
        CodegenTests.AssertMatchesSimulator(project, "c", 20);

        var output = Generate(project);
        Assert.Null(output.FileOf("Point"));
        var move = output.FileOf("Move")!.Content;
        Assert.Contains("#include \"natives/my_point.h\"", move);
        Assert.Contains("my_point at;", move);
        Assert.Contains("my_point_array path;", move);
        Assert.Contains("my_point *other;", move);
        Assert.Contains(output.Files, f => f.Path == "natives/my_point.c" && f.Content.Contains("my_point_read"));
    }

    // ------------------------------------------------------------------ names

    [Fact]
    public void KeywordsAndLibrariesGetNamesC()
    {
        var project = Project("name: p\nsources: [types/*.yaml]\n",
            ("Static.yaml", "struct: static\nfields:\n  - int: u8\n  - kind: u8\n"),
            ("Pick.yaml", "variant: Pick\ntag: u8\ncases:\n  - {name: kind, tag: 1, type: u8}\n  - {name: while, tag: 2}\n"));
        var output = Generate(project);
        var header = output.Files.Single(f => f.Path == "static_.h").Content;
        Assert.Contains("struct static_ {", header);
        Assert.Contains("uint8_t int_;", header);
        Assert.Contains("uint8_t kind_;", output.Files.Single(f => f.Path == "Pick.h").Content);
        CodegenTests.AssertMatchesSimulator(project, "c", 20);
    }

    // ------------------------------------------------------------------ the runtime

    [Fact]
    public void HalfFloatsConvertLikeDotNet()
    {
        var random = new Random(7);
        var doubles = new List<double> { 0, -0.0, 1, 1.5, 65504, 65519.99, 65520, 1e-8, 5.960464477539063e-8, 2.9802322387695312e-8, 2.98023223876953e-8, 6.1e-5, double.PositiveInfinity };
        for (var i = 0; i < 4000; i++) doubles.Add((random.NextDouble() - 0.5) * Math.Pow(2, random.Next(-30, 18)));
        var input = new StringBuilder();
        foreach (var d in doubles) input.Append(CultureInfo.InvariantCulture, $"{BitConverter.DoubleToUInt64Bits(d):x16}\n");

        var output = RunRuntime($$"""
            #include <stdio.h>
            #include <string.h>
            #include "formatstudio.h"

            int main(void)
            {
                unsigned long long bits;
                while (scanf("%llx", &bits) == 1)
                {
                    double d;
                    memcpy(&d, &bits, sizeof d);
                    uint16_t half = fs_f64_to_f16(d);
                    double back = fs_f16_to_f64(half);
                    unsigned long long back_bits;
                    memcpy(&back_bits, &back, sizeof back);
                    printf("%04x %016llx\n", half, back_bits);
                }

                return 0;
            }
            """, input.ToString());
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(doubles.Count, lines.Length);
        for (var i = 0; i < doubles.Count; i++)
        {
            var half = (Half)doubles[i];
            var parts = lines[i].Split(' ');
            Assert.True(BitConverter.HalfToUInt16Bits(half) == ushort.Parse(parts[0], NumberStyles.HexNumber), $"{doubles[i]:R}: {parts[0]} instead of {BitConverter.HalfToUInt16Bits(half):x4}");
            Assert.Equal(BitConverter.DoubleToUInt64Bits((double)half), ulong.Parse(parts[1], NumberStyles.HexNumber));
        }
    }

    private static string RunRuntime(string main, string input)
    {
        var c = Compiler();
        var directory = Path.Combine(Path.GetTempPath(), "format-studio-ctest-" + Guid.NewGuid().ToString("N"));
        try
        {
            var output = new GeneratedOutput();
            foreach (var (file, text) in CGenerator.RuntimeSources()) output.Files.Add(new GeneratedFile(file, text));
            return c.Run(c.Build(output, [new GeneratedFile("main.c", main)], directory), input).Replace("\r\n", "\n");
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Utf8IsValidatedLikeDotNet()
    {
        var random = new Random(11);
        var strict = new UTF8Encoding(false, true);
        var samples = new List<byte[]>();
        foreach (var hex in new[] { "", "706C61696E", "C3A9", "C080", "EDA080", "F4908080", "F09F9880", "E282", "80" }) samples.Add(Convert.FromHexString(hex));
        for (var i = 0; i < 3000; i++)
        {
            var bytes = new byte[random.Next(1, 6)];
            for (var j = 0; j < bytes.Length; j++) bytes[j] = random.Next(3) == 0 ? (byte)random.Next(256) : (byte)(random.Next(4) switch { 0 => 0xC2 + random.Next(0x1E), 1 => 0x80 + random.Next(0x40), 2 => 0xE0 + random.Next(0x15), _ => 0xF0 + random.Next(5) });
            samples.Add(bytes);
        }

        var input = string.Join("\n", samples.Select(s => s.Length == 0 ? "-" : Convert.ToHexString(s))) + "\n";
        var output = RunRuntime("""
            #include <stdio.h>
            #include <stdlib.h>
            #include <string.h>
            #include "formatstudio.h"

            int main(void)
            {
                char line[64];
                while (fgets(line, sizeof line, stdin) != NULL)
                {
                    uint8_t bytes[32];
                    size_t size = 0;
                    for (const char *c = line; c[0] != '\n' && c[0] != '-' && c[1] != '\n' && c[0] != 0; c += 2)
                    {
                        char pair[3] = { c[0], c[1], 0 };
                        bytes[size++] = (uint8_t)strtoul(pair, NULL, 16);
                    }

                    fs_arena arena;
                    fs_arena_init(&arena);
                    fs_reader reader;
                    fs_reader_init(&reader, bytes, size, &arena);
                    fs_read_string(&reader, size, FS_UTF8, true);
                    printf("%d\n", !fs_reader_failed(&reader));
                    fs_arena_free(&arena);
                }

                return 0;
            }
            """, input);
        var answers = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(samples.Count, answers.Length);
        for (var i = 0; i < samples.Count; i++)
        {
            bool valid;
            try
            {
                strict.GetString(samples[i]);
                valid = true;
            }
            catch (DecoderFallbackException)
            {
                valid = false;
            }

            Assert.True(valid == (answers[i] == "1"), $"{Convert.ToHexString(samples[i])}: .NET says {valid}, the runtime {answers[i]}");
        }
    }

    [Fact]
    public void ArenasAndRoundingWork()
    {
        var output = RunRuntime("""
            #include <stdio.h>
            #include "formatstudio.h"

            int main(void)
            {
                // Halves round to even, like Math.Round.
                printf("%g %g %g %g %g\n", fs_round_even(0.5), fs_round_even(1.5), fs_round_even(2.5), fs_round_even(-0.5), fs_round_even(-2.5));
                fs_arena arena;
                fs_arena_init(&arena);
                unsigned char *a = fs_arena_alloc(&arena, 100000);
                unsigned char *b = fs_arena_alloc(&arena, 3);
                unsigned char *c = fs_arena_alloc(&arena, 3);
                printf("%d %d %d\n", a[99999], b[0] == 0 && c[0] == 0, (unsigned long)b % 16 == 0);
                fs_arena_free(&arena);
                return 0;
            }
            """, "");
        Assert.Equal("0 2 2 -0 -2\n0 1 1\n", output);
    }
}
