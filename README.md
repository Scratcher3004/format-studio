# Format Studio

A tool for describing, analysing and simulating binary data formats, and for generating code from the descriptions.

Formats are written in a small YAML DSL, one file per type, grouped into projects. Format Studio validates them,
encodes and decodes arbitrary values with an annotated byte view, fuzzes round trips, guesses which packet some bytes
are, runs test cases (known encodings, captures, whole packets, expected errors, fuzzing), imports external schemas, generates C# (spans or streams), Java and C, and writes markdown documentation with the layout table of every structure. It handles little- and big-endian
formats, LEB128 and zigzag varints, length prefixes of any width, conditional and computed fields, tagged unions with
inline or external tags, bit fields, fixed-point numbers and NBT. Very custom bit-level formats are out of scope.

```yaml
packet: Particle
id: 0x27
fields:
  - particleId: varint32
  - name: data
    type: ParticleData
    tag: particleId
  - name: count
    type: varint32
    computed: len(matches)
  - name: matches
    type: CommandMatch[count]
```

## Quick start

Requires the .NET 10 SDK.

```
dotnet run --project src/FormatStudio.Cli -- new my-format --endian big
dotnet run --project src/FormatStudio.Cli -- test --project samples/java-protocol
dotnet run --project src/FormatStudio.Web -- --workspace samples --urls http://localhost:5180
```

## Repository

| Folder | |
|---|---|
| `src/FormatStudio.Core` | Model, YAML DSL, project loader, validator, simulator, code generation |
| `src/FormatStudio.Minecraft` | The `minecraft` library: NBT, the netty generator, Identifier, Vec3, BlockPos, ChunkPos |
| `src/FormatStudio.Cli` | `format-studio` command-line tool |
| `src/FormatStudio.Web` | Web UI (Blazor Server, MudBlazor) |
| `src/FormatStudio.Importers.Mojang` | Importer for [Mojang/bedrock-protocol-docs](https://github.com/Mojang/bedrock-protocol-docs) |
| `src/FormatStudio.Runtime` | Runtime for the generated C# (spans and streams) |
| `src/FormatStudio.Runtime.Java` | Runtime for the generated Java (written into the output by default) |
| `src/FormatStudio.Runtime.C` | Runtime for the generated C (written into the output by default) |
| `src/FormatStudio.Testing` | Runs test cases and random values against generated C#, Java and C (`test --target`, `ProjectSuite` for your own tests), and checks the [memory generators](docs/memory.md) |
| `tests/FormatStudio.Tests` | Tests |
| `samples/java-protocol` | Part of the Minecraft Java protocol as a sample project |

## Documentation

- [Projects and DSL](docs/dsl.md): project files, definitions, types, expressions, JSON values
- [Command line and web UI](docs/usage.md)
- [Testing a format](docs/testing.md): test cases, expectations, suites, reports for CI
- [Projects in the web UI](docs/web-projects.md): start page, project URLs, planned hosted mode
- [Libraries](docs/libraries.md): library projects, `.fslib` packages, dependencies
- [Native types of your own](docs/natives.md): declarations, .NET plugins, which plugins are loaded
- [Importers](docs/importers.md)
- [Code generation](docs/codegen.md): targets, generators, checking generated code against the simulator
- [C# generators](docs/csharp.md), [Java generator](docs/java.md) and [C generator](docs/c.md): generated code and runtimes
- [Memory layouts](docs/memory.md): Java `MemorySegment` accessors and GLSL std430 structs for GPU buffers and mapped files
- [Documentation](docs/docs.md): layout tables made from the definitions, composed with your own text into markdown documents
- [Netty generator](docs/netty.md): Java records with Minecraft `StreamCodec`s, from the `minecraft` library
- [Writing a code generator](docs/generators.md): the generator SDK (`CodeEmitter`) for other languages

## Tests

`dotnet test FormatStudio.slnx`: DSL round trips and errors, expressions, the codec (varints, byte orders, variants,
bit fields, sized sections, NBT in all four flavors), the importer on a synthetic schema, the sample project's test cases
and random round trips, and the generated code of every generator (C# compiled with Roslyn, Java with `javac` when a
JDK is found via `FORMAT_STUDIO_JDK`, `JAVA_HOME` or the PATH, C with `cc`, `gcc` or `clang` when one is found via
`FORMAT_STUDIO_CC`, `CC` or the PATH) checked byte for byte against the simulator. The GLSL tests need `glslc` or
`glslangValidator` (`FORMAT_STUDIO_GLSLC` or the PATH).

## License

MIT, see [LICENSE](LICENSE).
