using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using FormatStudio.Codegen;
using FormatStudio.Codegen.C;
using FormatStudio.Codegen.CSharp;
using FormatStudio.Codegen.Java;
using FormatStudio.Projects;

namespace FormatStudio.Testing;

/// <summary>
/// Bytes for the generated code to read and write back: as a type (<see cref="Type"/>), or as the packet a registry
/// reads for an id (<see cref="Registry"/>: a protocol's name, or "" for the registry of a project without protocols).
/// </summary>
internal sealed record HarnessJob(string? Type, string? Registry, ulong Id, byte[] Bytes)
{
    public static HarnessJob OfType(string type, byte[] bytes) => new(type, null, 0, bytes);
    public static HarnessJob OfPacket(string registry, ulong id, byte[] bytes) => new(null, registry, id, bytes);
}

/// <summary>
/// What the generated code made of a job: the bytes it wrote back, or the error it threw. A registry job also has the
/// name of the packet the registry read; <see cref="Unknown"/> when the registry has no packet with the id.
/// </summary>
internal sealed record HarnessAnswer(byte[]? Bytes, string? Error, string? Packet, bool Unknown, TimeSpan Duration)
{
    public bool Success => Error == null && !Unknown;
}

/// <summary>
/// The generated code of a target, compiled with a small program that runs <see cref="HarnessJob"/>s: C# in this
/// process (Roslyn), Java in one JVM per batch. Only the types and registries the jobs need are part of it.
/// </summary>
internal abstract class TargetHarness : IDisposable
{
    public abstract IReadOnlyList<HarnessAnswer> Run(IReadOnlyList<HarnessJob> jobs);

    public virtual void Dispose()
    {
    }

    /// <summary>Compiles the target's generated code with a harness for <paramref name="types"/> and <paramref name="registries"/>.</summary>
    public static TargetHarness Create(FormatProject project, CodegenTarget target, GeneratedOutput output, TargetTools tools,
        IReadOnlyCollection<string> types, IReadOnlyCollection<string> registries)
    {
        return project.Generators.Get(target.Generator) switch
        {
            CSharpGenerator csharp => new CSharpHarness(output, CSharpOptions.From(target.Options, csharp.Io),
                tools.CSharpRuntime ?? throw new GeneratedCodeException("No C# runtime to compile the generated code against"), types, registries,
                type => project.Find(type) is { } definition ? CSharpNames.TypeName(project, definition) : type),
            JavaGenerator => new JavaHarness(output, JavaOptions.From(target.Options),
                tools.Java ?? throw new GeneratedCodeException(JavaToolchain.Missing), types, registries,
                type => project.Find(type) is { } definition ? JavaNames.TypeName(project, definition) : type),
            CGenerator => new CHarness(output, COptions.From(target.Options),
                tools.C ?? throw new GeneratedCodeException(CToolchain.Missing), types, registries,
                type => project.Find(type) is { } definition ? CNames.TypeName(project, definition, COptions.From(target.Options).Prefix) : type),
            _ => throw new GeneratedCodeException($"Tests run against C#, Java and C targets, not {target.Generator}"),
        };
    }

    /// <summary>
    /// The jobs as lines for a harness process, <c>T type hex</c> or <c>R registry id hex</c> (<c>-</c> for the registry of a
    /// project without protocols).
    /// </summary>
    protected static string JobLines(IEnumerable<HarnessJob> jobs)
    {
        var input = new StringBuilder();
        foreach (var job in jobs)
        {
            input.Append(job.Type != null
                ? $"T {job.Type} {Convert.ToHexString(job.Bytes)}\n"
                : $"R {(job.Registry!.Length == 0 ? "-" : job.Registry)} {job.Id} {Convert.ToHexString(job.Bytes)}\n");
        }

        return input.ToString();
    }

    /// <summary>The answers of a harness process, <c>ok nanos packet hex</c>, <c>err nanos message</c> or <c>unknown nanos</c>, one per job.</summary>
    protected static IReadOnlyList<HarnessAnswer> Answers(string output, int jobs, string language)
    {
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length != jobs) throw new GeneratedCodeException($"The {language} harness answered {lines.Length} of {jobs} jobs");
        return lines.Select(Answer).ToList();
    }

    private static HarnessAnswer Answer(string line)
    {
        var parts = line.TrimEnd('\r').Split(' ', 4);
        var duration = TimeSpan.FromTicks(long.Parse(parts[1], CultureInfo.InvariantCulture) / 100);
        return parts[0] switch
        {
            "ok" => new HarnessAnswer(Convert.FromHexString(parts[3]), null, parts[2] == "-" ? null : parts[2], false, duration),
            "unknown" => new HarnessAnswer(null, null, null, true, duration),
            _ => new HarnessAnswer(null, string.Join(' ', parts.Skip(2)), null, false, duration),
        };
    }

    /// <summary>A registry's class below the target's namespace or package: <c>Packets</c> or <c>Packets.Protocol</c>.</summary>
    protected static string RegistryClass(string registryOption, string registry) => registry.Length == 0 ? registryOption : $"{registryOption}.{registry}";

    /// <summary>The harness's method for a type; prefixed, so that a type can't be named like the harness's own members.</summary>
    protected static string TypeMethod(string type) => "T_" + type;

    /// <summary>The harness's method for a registry.</summary>
    protected static string RegistryMethod(string registry) => "R_" + registry;

    private sealed class CSharpHarness : TargetHarness
    {
        private readonly Dictionary<string, Func<byte[], byte[]>> _types;
        private readonly Dictionary<string, Func<uint, byte[], (string Name, byte[] Bytes)?>> _registries;

        /// <param name="className">The generated class of a type name.</param>
        public CSharpHarness(GeneratedOutput output, CSharpOptions options, Assembly runtime, IReadOnlyCollection<string> types, IReadOnlyCollection<string> registries,
            Func<string, string> className)
        {
            var assembly = GeneratedCodeVerifier.Compile(output, Source(options, types, registries, className), runtime);
            var harness = assembly.GetType("Harness")!;
            _types = (Dictionary<string, Func<byte[], byte[]>>)harness.GetField("Types")!.GetValue(null)!;
            _registries = (Dictionary<string, Func<uint, byte[], (string, byte[])?>>)harness.GetField("Registries")!.GetValue(null)!;
        }

        public override IReadOnlyList<HarnessAnswer> Run(IReadOnlyList<HarnessJob> jobs) => jobs.Select(Run).ToList();

        private HarnessAnswer Run(HarnessJob job)
        {
            var watch = Stopwatch.StartNew();
            try
            {
                if (job.Type != null) return new HarnessAnswer(_types[job.Type](job.Bytes), null, null, false, watch.Elapsed);
                // The registries take a uint id; a larger one is no packet's.
                var packet = job.Id <= uint.MaxValue ? _registries[job.Registry!]((uint)job.Id, job.Bytes) : null;
                return packet is { } read
                    ? new HarnessAnswer(read.Bytes, null, read.Name, false, watch.Elapsed)
                    : new HarnessAnswer(null, null, null, true, watch.Elapsed);
            }
            catch (Exception e)
            {
                return new HarnessAnswer(null, $"{e.GetType().Name}: {e.Message}", null, false, watch.Elapsed);
            }
        }

        /// <summary>The harness's method for a type: a type with arguments (<c>Name(1,2)</c>) is made an identifier.</summary>
        private static string CSharpMethod(string type) => TypeMethod(new string(type.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_').ToArray()));

        /// <summary>
        /// A static class <c>Harness</c> with <c>Types</c> (type name → read the bytes, write the value back) and
        /// <c>Registries</c> (registry → read the packet with the id, give its name and write it back; null for an unknown id).
        /// </summary>
        private static string Source(CSharpOptions options, IReadOnlyCollection<string> types, IReadOnlyCollection<string> registries, Func<string, string> className)
        {
            var stream = options.Io == CSharpIo.Stream;
            var builder = new StringBuilder();
            builder.AppendLine($"using {options.RuntimeNamespace};");
            builder.AppendLine("public static class Harness {");
            builder.AppendLine("  public static readonly global::System.Collections.Generic.Dictionary<string, global::System.Func<byte[], byte[]>> Types = new() {");
            foreach (var type in types) builder.AppendLine($"    [\"{type}\"] = {CSharpMethod(type)},");
            builder.AppendLine("  };");
            builder.AppendLine("  public static readonly global::System.Collections.Generic.Dictionary<string, global::System.Func<uint, byte[], (string Name, byte[] Bytes)?>> Registries = new() {");
            foreach (var registry in registries) builder.AppendLine($"    [\"{registry}\"] = {RegistryMethod(registry)},");
            builder.AppendLine("  };");

            // A length of -1 reads like a network stream: counts and the end are only known from the data.
            var newReader = stream ? $"new {options.ReaderType}(new global::System.IO.MemoryStream(data), -1)" : $"new {options.ReaderType}(data)";
            var pass = stream ? "reader" : "ref reader";
            var checkEnd = stream
                ? "if (!reader.AtEnd) throw new global::System.Exception(\"bytes left\");"
                : "if (reader.Remaining != 0) throw new global::System.Exception($\"{reader.Remaining} bytes left\");";
            var write = stream
                ? $"var buffer = new global::System.IO.MemoryStream(); value.Write(new {options.WriterType}(buffer)); return buffer.ToArray();"
                : $"var buffer = new global::System.Buffers.ArrayBufferWriter<byte>(); var writer = new {options.WriterType}(buffer); value.Write(ref writer); return buffer.WrittenSpan.ToArray();";
            foreach (var type in types)
            {
                // A struct with parameters is "Name(1,2)": its arguments are literals that the parameter types hold (the planner checks).
                var open = type.IndexOf('(');
                var arguments = open < 0 ? "" : ", " + type[(open + 1)..^1];
                var writeValue = write.Replace("value.Write(ref writer)", $"value.Write(ref writer{arguments})").Replace($"value.Write(new {options.WriterType}(buffer))", $"value.Write(new {options.WriterType}(buffer){arguments})");
                builder.AppendLine($$"""
                      static byte[] {{CSharpMethod(type)}}(byte[] data) {
                        var reader = {{newReader}};
                        var value = global::{{options.Namespace}}.{{className(open < 0 ? type : type[..open])}}.Read({{pass}}{{arguments}});
                        {{checkEnd}}
                        {{writeValue}}
                      }
                    """);
            }

            foreach (var registry in registries)
            {
                var registryClass = $"global::{options.Namespace}.{RegistryClass(options.Registry, registry)}";
                builder.AppendLine($$"""
                      static (string Name, byte[] Bytes)? {{RegistryMethod(registry)}}(uint id, byte[] data) {
                        var reader = {{newReader}};
                        var visitor = new PacketWriter();
                        if (!{{registryClass}}.Dispatch(id, {{pass}}, ref visitor)) return null;
                        {{checkEnd}}
                        return ({{registryClass}}.NameOf(id) ?? "", visitor.Bytes ?? []);
                      }
                    """);
            }

            if (registries.Count > 0)
            {
                var writePacket = stream
                    ? $"var buffer = new global::System.IO.MemoryStream(); packet.Write(new {options.WriterType}(buffer)); Bytes = buffer.ToArray();"
                    : $"var buffer = new global::System.Buffers.ArrayBufferWriter<byte>(); var writer = new {options.WriterType}(buffer); packet.Write(ref writer); Bytes = buffer.WrittenSpan.ToArray();";
                builder.AppendLine($$"""
                      struct PacketWriter : {{options.VisitorInterface}} {
                        public byte[]? Bytes;
                        public void Visit<T>(ref T packet) where T : {{options.PacketInterface}}<T> {
                          {{writePacket}}
                        }
                      }
                    """);
            }

            builder.AppendLine("}");
            return builder.ToString();
        }
    }

    private sealed class JavaHarness : TargetHarness
    {
        private readonly JavaToolchain _java;
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "format-studio-java-" + Guid.NewGuid().ToString("N"));
        private readonly string _classes;

        /// <param name="className">The generated class of a type name.</param>
        public JavaHarness(GeneratedOutput output, JavaOptions options, JavaToolchain java, IReadOnlyCollection<string> types, IReadOnlyCollection<string> registries,
            Func<string, string> className)
        {
            _java = java;
            try
            {
                _classes = java.Compile(output, Source(options, types, registries, className), _directory, options.Records ? 16 : 8);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public override IReadOnlyList<HarnessAnswer> Run(IReadOnlyList<HarnessJob> jobs)
        {
            if (jobs.Count == 0) return [];
            return Answers(_java.Run(_classes, "Harness", JobLines(jobs)), jobs.Count, "Java");
        }

        public override void Dispose()
        {
            try
            {
                if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
            }
            catch (IOException)
            {
            }
        }

        private static string Source(JavaOptions options, IReadOnlyCollection<string> types, IReadOnlyCollection<string> registries, Func<string, string> className)
        {
            var builder = new StringBuilder();
            builder.AppendLine($"import {options.RuntimePackage}.*;");
            builder.AppendLine("""
                import java.io.*;
                import java.nio.charset.StandardCharsets;

                public final class Harness {
                    public static void main(String[] args) throws Exception {
                        BufferedReader in = new BufferedReader(new InputStreamReader(System.in, StandardCharsets.UTF_8));
                        PrintStream out = new PrintStream(new FileOutputStream(FileDescriptor.out), false, "UTF-8");
                        String line;
                        while ((line = in.readLine()) != null) {
                            if (line.isEmpty()) continue;
                            String[] parts = line.split(" ", -1);
                            long start = System.nanoTime();
                            try {
                                String answer = parts[0].equals("T")
                                    ? "- " + toHex(roundTrip(parts[1], fromHex(parts[2])))
                                    : dispatch(parts[1], Long.parseLong(parts[2]), fromHex(parts[3]));
                                long time = System.nanoTime() - start;
                                out.println(answer == null ? "unknown " + time : "ok " + time + " " + answer);
                            } catch (Exception e) {
                                long time = System.nanoTime() - start;
                                out.println("err " + time + " " + e.getClass().getSimpleName() + ": " + String.valueOf(e.getMessage()).replace('\n', ' '));
                            }
                        }
                        out.flush();
                    }

                    static byte[] fromHex(String hex) {
                        byte[] bytes = new byte[hex.length() / 2];
                        for (int i = 0; i < bytes.length; i++) bytes[i] = (byte) Integer.parseInt(hex.substring(2 * i, 2 * i + 2), 16);
                        return bytes;
                    }

                    static String toHex(byte[] bytes) {
                        StringBuilder builder = new StringBuilder();
                        for (byte b : bytes) builder.append(String.format("%02X", b & 0xFF));
                        return builder.toString();
                    }

                    static byte[] write(FormatSerializable value, FormatReader reader) throws IOException {
                        if (!reader.atEnd()) throw new IllegalStateException("bytes left");
                        ByteArrayOutputStream buffer = new ByteArrayOutputStream();
                        value.write(new FormatWriter(buffer));
                        return buffer.toByteArray();
                    }

                    static byte[] roundTrip(String type, byte[] data) throws Exception {
                        // No length: reads like a network stream, counts and the end are only known from the data.
                        FormatReader reader = new FormatReader(new ByteArrayInputStream(data));
                """);
            // An if per type: a switch whose only label is a throwing default would leave the code after it unreachable.
            foreach (var type in types)
            {
                // A struct with parameters is "Name(1,2)": read and written by reflection with the arguments.
                if (type.IndexOf('(') is var open and >= 0)
                {
                    // Long literals: an argument above Integer.MAX_VALUE (a u32 parameter) is no int literal.
                    var arguments = string.Join(", ", type[(open + 1)..^1].Split(',').Select(a => a + "L"));
                    builder.AppendLine($"        if (type.equals(\"{type}\")) return withParameters(\"{options.Package}.{className(type[..open])}\", new long[] {{ {arguments} }}, reader);");
                }
                else
                    builder.AppendLine($"        if (type.equals(\"{type}\")) return write({options.Package}.{className(type)}.read(reader), reader);");
            }

            builder.AppendLine("""
                        throw new IllegalArgumentException(type);
                    }

                    static Object convert(Class<?> type, long value) {
                        // A value that does not fit the parameter is an error, not truncated: the simulator rejects it as well.
                        if (type == int.class && value == (int) value) return (int) value;
                        if (type == long.class) return value;
                        if (type == short.class && value == (short) value) return (short) value;
                        if (type == byte.class && value == (byte) value) return (byte) value;
                        throw new IllegalArgumentException(value + " does not fit the parameter type " + type);
                    }

                    static byte[] withParameters(String className, long[] arguments, FormatReader reader) throws Exception {
                        Class<?> type = Class.forName(className);
                        java.lang.reflect.Method read = null;
                        java.lang.reflect.Method write = null;
                        for (java.lang.reflect.Method method : type.getMethods()) {
                            Class<?>[] parameters = method.getParameterTypes();
                            if (parameters.length != arguments.length + 1) continue;
                            if (method.getName().equals("read") && parameters[0] == FormatReader.class) read = method;
                            if (method.getName().equals("write") && parameters[0] == FormatWriter.class) write = method;
                        }

                        if (read == null || write == null) throw new IllegalArgumentException(className + " has no read and write with " + arguments.length + " parameters");
                        Object[] readArguments = new Object[arguments.length + 1];
                        Object[] writeArguments = new Object[arguments.length + 1];
                        readArguments[0] = reader;
                        for (int i = 0; i < arguments.length; i++) {
                            readArguments[i + 1] = convert(read.getParameterTypes()[i + 1], arguments[i]);
                            writeArguments[i + 1] = convert(write.getParameterTypes()[i + 1], arguments[i]);
                        }

                        Object value;
                        try {
                            value = read.invoke(null, readArguments);
                        } catch (java.lang.reflect.InvocationTargetException e) {
                            throw e.getCause() instanceof Exception ? (Exception) e.getCause() : e;
                        }

                        if (!reader.atEnd()) throw new IllegalStateException("bytes left");
                        ByteArrayOutputStream buffer = new ByteArrayOutputStream();
                        writeArguments[0] = new FormatWriter(buffer);
                        try {
                            write.invoke(value, writeArguments);
                        } catch (java.lang.reflect.InvocationTargetException e) {
                            throw e.getCause() instanceof Exception ? (Exception) e.getCause() : e;
                        }

                        return buffer.toByteArray();
                    }

                    /** The packet's name and hex, or null for an id the registry doesn't know. */
                    static String dispatch(String registry, long id, byte[] data) throws IOException {
                        // The registries take an int id; a larger one is no packet's.
                        if (id > Integer.MAX_VALUE) return null;
                        FormatReader reader = new FormatReader(new ByteArrayInputStream(data));
                """);
            foreach (var registry in registries)
            {
                var registryClass = $"{options.Package}.{RegistryClass(options.Registry, registry)}";
                builder.AppendLine($"        if (registry.equals(\"{(registry.Length == 0 ? "-" : registry)}\")) " +
                                   $"return packet({registryClass}.read((int) id, reader), {registryClass}.nameOf((int) id), reader);");
            }

            builder.AppendLine("""
                        throw new IllegalArgumentException(registry);
                    }

                    static String packet(FormatPacket packet, String name, FormatReader reader) throws IOException {
                        return packet == null ? null : name + " " + toHex(write(packet, reader));
                    }
                }
                """);
            return builder.ToString();
        }
    }

    private sealed class CHarness : TargetHarness
    {
        private readonly CToolchain _c;
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "format-studio-c-" + Guid.NewGuid().ToString("N"));
        private readonly string _program;

        /// <param name="cName">The generated C name of a type name.</param>
        public CHarness(GeneratedOutput output, COptions options, CToolchain c, IReadOnlyCollection<string> types, IReadOnlyCollection<string> registries,
            Func<string, string> cName)
        {
            _c = c;
            try
            {
                _program = c.Build(output, [new GeneratedFile("harness.c", Source(options, types, registries, cName))], _directory);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public override IReadOnlyList<HarnessAnswer> Run(IReadOnlyList<HarnessJob> jobs)
        {
            if (jobs.Count == 0) return [];
            return Answers(_c.Run(_program, JobLines(jobs)), jobs.Count, "C");
        }

        public override void Dispose()
        {
            try
            {
                if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
            }
            catch (IOException)
            {
            }
        }

        /// <summary>
        /// A program that answers the lines of <see cref="TargetHarness.JobLines"/>: it reads a type or packet and writes it back.
        /// A registry's packets are visited through its <c>FOR_EACH</c> macro.
        /// </summary>
        private static string Source(COptions options, IReadOnlyCollection<string> types, IReadOnlyCollection<string> registries, Func<string, string> cName)
        {
            var runtime = options.RuntimeFolder.Length == 0 ? "formatstudio.h" : $"{options.RuntimeFolder}/formatstudio.h";
            var registryName = options.Prefix + options.Registry;
            var builder = new StringBuilder();
            builder.AppendLine("""
                #include <stdio.h>
                #include <stdlib.h>
                #include <string.h>
                #include <time.h>
                """);
            builder.AppendLine($"#include \"{runtime}\"");
            foreach (var type in types) builder.AppendLine($"#include \"{cName(type)}.h\"");
            if (registries.Count > 0) builder.AppendLine($"#include \"{registryName}.h\"");
            builder.AppendLine("""

                typedef struct harness_context { fs_writer *out; } harness_context;

                static long long now_nanos(void)
                {
                    struct timespec time;
                    timespec_get(&time, TIME_UTC);
                    return (long long)time.tv_sec * 1000000000LL + time.tv_nsec;
                }

                static int hex_digit(int c)
                {
                    return c >= '0' && c <= '9' ? c - '0' : c >= 'a' && c <= 'f' ? c - 'a' + 10 : c >= 'A' && c <= 'F' ? c - 'A' + 10 : 0;
                }

                /// The result of reading, then writing back: 0 failed (error is set), 1 done.
                static int finish(fs_reader *reader, fs_writer *out, char *error, size_t error_size)
                {
                    if (!fs_reader_failed(reader) && fs_reader_remaining(reader) != 0)
                        fs_reader_failf(reader, "%zu bytes left", fs_reader_remaining(reader));
                    if (fs_reader_failed(reader))
                    {
                        snprintf(error, error_size, "%s", reader->error.message);
                        return 0;
                    }

                    if (fs_writer_failed(out))
                    {
                        snprintf(error, error_size, "%s", out->error.message);
                        return 0;
                    }

                    return 1;
                }
                """);
            foreach (var type in types)
            {
                var name = cName(type);
                builder.AppendLine($$"""

                    static int type_{{name}}(const uint8_t *data, size_t size, fs_writer *out, char *error, size_t error_size)
                    {
                        fs_arena arena;
                        fs_arena_init(&arena);
                        fs_reader reader;
                        fs_reader_init(&reader, data, size, &arena);
                        {{name}} value = {{name}}_read(&reader);
                        if (!fs_reader_failed(&reader)) {{name}}_write(out, &value);
                        int done = finish(&reader, out, error, error_size);
                        fs_arena_free(&arena);
                        return done;
                    }
                    """);
            }

            var index = 0;
            foreach (var registry in registries)
            {
                var prefix = registry.Length == 0 ? registryName : $"{registryName}_{registry}";
                builder.AppendLine($$"""

                    #define VISIT_{{index}}(T, ID) static void visit_{{index}}_##T(void *context, T *packet) { T##_write(((harness_context *)context)->out, packet); }
                    {{prefix}}_FOR_EACH(VISIT_{{index}})
                    #define SET_{{index}}(T, ID) visitor.visit_##T = visit_{{index}}_##T;

                    /// 2 for an id that isn't a packet's.
                    static int registry_{{index}}(uint32_t id, const uint8_t *data, size_t size, fs_writer *out, char *error, size_t error_size)
                    {
                        fs_arena arena;
                        fs_arena_init(&arena);
                        fs_reader reader;
                        fs_reader_init(&reader, data, size, &arena);
                        harness_context context = { out };
                        {{prefix}}_visitor visitor;
                        memset(&visitor, 0, sizeof visitor);
                        visitor.context = &context;
                        {{prefix}}_FOR_EACH(SET_{{index}})
                        int done = {{prefix}}_dispatch(id, &reader, &visitor) ? finish(&reader, out, error, error_size) : 2;
                        fs_arena_free(&arena);
                        return done;
                    }

                    static const char *registry_name_{{index}}(uint32_t id) { return {{prefix}}_name_of(id); }
                    """);
                index++;
            }

            builder.AppendLine("""

                static void print_hex(const uint8_t *data, size_t size)
                {
                    for (size_t i = 0; i < size; i++) printf("%02X", data[i]);
                }

                static char *read_line(void)
                {
                    size_t capacity = 4096, length = 0;
                    char *line = (char *)malloc(capacity);
                    int c;
                    while ((c = fgetc(stdin)) != EOF && c != '\n')
                    {
                        if (length + 2 > capacity) line = (char *)realloc(line, capacity *= 2);
                        line[length++] = (char)c;
                    }

                    if (c == EOF && length == 0)
                    {
                        free(line);
                        return NULL;
                    }

                    line[length] = 0;
                    return line;
                }

                int main(void)
                {
                    char *line;
                    while ((line = read_line()) != NULL)
                    {
                        if (line[0] == 0)
                        {
                            free(line);
                            continue;
                        }

                        // T type hex | R registry id hex
                        char *fields[4] = { NULL, NULL, NULL, NULL };
                        int count = 0;
                        char *cursor = line;
                        int wanted = line[0] == 'T' ? 3 : 4;
                        while (count < wanted - 1)
                        {
                            fields[count++] = cursor;
                            char *space = strchr(cursor, ' ');
                            if (space == NULL) break;
                            *space = 0;
                            cursor = space + 1;
                        }

                        fields[count++] = cursor;
                        const char *hex = fields[count - 1];
                        size_t size = strlen(hex) / 2;
                        uint8_t *data = (uint8_t *)malloc(size + 1);
                        for (size_t i = 0; i < size; i++) data[i] = (uint8_t)(hex_digit(hex[2 * i]) * 16 + hex_digit(hex[2 * i + 1]));
                        fs_writer out;
                        fs_writer_init(&out);
                        char error[256] = "";
                        const char *packet = "-";
                        int done = 0;
                        long long start = now_nanos();
                        if (line[0] == 'T')
                        {
                            const char *type = fields[1];
                            (void)type;
                """);
            foreach (var type in types)
            {
                var name = cName(type);
                builder.AppendLine($"            if (strcmp(type, \"{type}\") == 0) done = type_{name}(data, size, &out, error, sizeof error);");
                builder.AppendLine("            else");
            }

            builder.AppendLine("""
                            snprintf(error, sizeof error, "unknown type");
                        }
                        else
                        {
                            const char *registry = fields[1];
                            uint32_t id = (uint32_t)strtoul(fields[2], NULL, 10);
                            (void)registry;
                            (void)id;
                            if (strtoull(fields[2], NULL, 10) > 0xFFFFFFFFull) done = 2;
                            else
                """);
            index = 0;
            foreach (var registry in registries)
            {
                builder.AppendLine($"            if (strcmp(registry, \"{(registry.Length == 0 ? "-" : registry)}\") == 0)");
                builder.AppendLine($"            {{ done = registry_{index}(id, data, size, &out, error, sizeof error); if (done == 1) packet = registry_name_{index}(id); }}");
                builder.AppendLine("            else");
                index++;
            }

            builder.AppendLine("""
                            snprintf(error, sizeof error, "unknown registry");
                        }

                        long long nanos = now_nanos() - start;
                        if (done == 1)
                        {
                            printf("ok %lld %s ", nanos, packet != NULL ? packet : "-");
                            print_hex(out.data, out.size);
                            printf("\n");
                        }
                        else if (done == 2)
                        {
                            printf("unknown %lld\n", nanos);
                        }
                        else
                        {
                            for (char *c = error; *c; c++) if (*c == '\n' || *c == '\r') *c = ' ';
                            printf("err %lld %s\n", nanos, error);
                        }

                        fs_writer_free(&out);
                        free(data);
                        free(line);
                    }

                    return 0;
                }
                """);
            return builder.ToString();
        }
    }
}
