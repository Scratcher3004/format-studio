# C generator

`c` generates C11: a header and a source file per definition, with `Name_read` and `Name_write` over memory buffers, and
a small runtime (`formatstudio.h`, `formatstudio.c`).

```yaml
codegen:
  - name: c
    generator: c
    output: generated/c          # inside the project folder
    options:
      prefix: proto_
```

| Option | Default | |
|---|---|---|
| `prefix` | none | Put in front of the names of generated types, functions and files (C has no namespaces): `proto_Handshake` |
| `registry` | `Packets` | The name (after the prefix) of the packet id dispatch |
| `validateRanges` | `false` | Check `min`/`max` of numeric fields when reading |
| `validateEnums` | `false` | Reject values that aren't enum members when reading (except flags enums and enums with `allowUnknown`) |
| `validateStrings` | `true` | Reject invalid UTF-8 or ASCII, and padding or fill with `check: strict` |
| `includeRuntime` | `true` | Write the runtime's sources into the output |
| `runtimeFolder` | none | The folder of the runtime below the output folder, e.g. `runtime` |

Definitions that are written by hand are skipped with `skipCodegen` in the definition, see
[code generation](codegen.md#skipping-definitions), which also describes what all generators share. The generated code
includes `Name.h` for them, so the folder or the include path needs a header that defines the type `Name` and declares
`Name_read` and `Name_write` as below.

## Using the code

Compile every `.c` file of the output (also those in `natives/`) and put the output folder on the include path. All
files are in that folder: `Name.h` and `Name.c` per definition, `Packets.h` and `Packets.c`, and the runtime.

```c
#include "Handshake.h"

fs_arena arena;                          // everything that is read lives here
fs_arena_init(&arena);

fs_reader reader;
fs_reader_init(&reader, data, size, &arena);
Handshake handshake = Handshake_read(&reader);
if (fs_reader_failed(&reader))
    fprintf(stderr, "%s (at %zu)\n", reader.error.message, reader.error.offset);

fs_writer writer;
fs_writer_init(&writer);                 // grows; fs_writer_init_buffer writes into a buffer of yours
Handshake_write(&writer, &handshake);
if (!fs_writer_failed(&writer)) send(writer.data, writer.size);
fs_writer_free(&writer);

fs_arena_free(&arena);
```

- **No return codes.** A reader or writer keeps the first failure (`error.code`, `error.message`, `error.offset`), and
  from then on reads give zeros and writes do nothing, so generated code runs on to its end and the caller checks
  once. The result of a failed read is zeroed or partial: don't use it. Writers fail for what can't be written (a
  missing conditional field, a fixed length that isn't met, a value out of range, a character the encoding doesn't
  have) and for a full fixed buffer.
- **Memory.** `Name_read` allocates arrays, strings, bytes and optional values from the reader's arena, which is freed
  all at once with `fs_arena_free`. The values are only valid until then. Readers never take ownership of the input,
  and copy what they keep.
- **Functions.** `Name Name_read(fs_reader *reader)` and `void Name_write(fs_writer *writer, const Name *value)`.
  A struct with [parameters](dsl.md#struct-parameters) takes them after the reader or writer:
  `Name_read(reader, size, wide)`.

## Types

| Format | C |
|---|---|
| `bool`, `u8` ... `u64`, `i8` ... `i64`, varints, zigzag | `bool`, `uint8_t` ... `int64_t` |
| `u24`, `i24`, `u40`, `i40` | Not supported yet: every definition that uses one is reported as an error ("u24 is not supported by the c generator yet"), the others are generated |
| `min(a, b, ...)`, `max(a, b, ...)`, `bitlen(x)` in expressions | Not supported yet: every definition that uses one is reported as an error ("bitlen() is not supported by the c generator yet"), the others are generated |
| `{align: N}` fields | Not supported yet: every definition that uses one is reported as an error ("align is not supported by the c generator yet"), the others are generated |
| [Bit regions](dsl.md#bit-regions): `bit`, `{uint: n}`, `{int: n}`, `{bitvar: g}`, `{bits: T}`, arrays with a `total`, `weight`, `virtual` fields | Not supported yet: every definition that uses one is reported as an error ("The type {bits: ...} is not supported by the c generator yet"), the others are generated |
| `sizeof(...)`, `crc32(...)` in computed fields, `verify: strict` | Not supported yet: every definition that uses one is reported as an error ("sizeof() and crc32() is not supported by the c generator yet", "verify is not supported by the c generator yet"), the others are generated; `verify: warn` needs nothing from generated code |
| `f32`, `f64` | `float`, `double` |
| `f16` | `uint16_t`: the half's bits (`fs_f16_to_f64` and `fs_f64_to_f16` convert) |
| `uuid` | `fs_uuid`, 16 bytes in RFC 4122 order |
| `string` | `fs_string {const char *data; size_t length}`: UTF-8, with a NUL after it, whatever the wire encoding (ASCII and Latin-1 are converted) |
| `bytes`, `nbt` | `fs_bytes {uint8_t *data; size_t length}` |
| `T[]` | `T_array {T *items; size_t length}`, defined where it is first used |
| `{map: ...}` | `K_V_map {K *keys; V *values; size_t length}`: two arrays of the same length, keeping order and duplicates |
| `T?`, and conditional fields | `T *`, `NULL` when missing |
| fixed point | `double` |
| enums | `typedef` of the wire type, and a `#define Name_member` per member |
| struct, packet, bit field | `struct Name` with a member per stored field (computed and const fields aren't stored) |
| variant | `struct Name { Name_case kind; union { ... }; }` with a union of the cases that have a value |

- Packets have `#define Name_ID`, their id (a number or, for text ids, a string).
- A variant's `kind` has the type of its tag enum, or `Name_case` with `Name_case_member` constants for a tag of its
  own. A variant with string tags also has `Name_case_of(reader, tag)` and `Name_tag_of(kind)`.
  `Name_read_case(reader, kind)` reads the case whose tag is known elsewhere; `Name_write_content` writes without the tag.
- Types that contain themselves (a variant case of its own type, a tree through `Node?` or `Node[]`) are reached
  through pointers: those fields are `Name *`, never `NULL` unless they are optional.
- Names that are C keywords get a `_` suffix (`static_`, `int_`); a variant case named `kind` is `kind_`. A library's
  definitions are named after the library (`geo_Vec3`), or after the dependency's `namespace` with dots as underscores.

## Packet registry

`Packets.h` has, per protocol (`Packets_LoginServerbound_...`) or for the whole project, a visitor with a callback per
packet, `dispatch`, `name_of` and the ids:

```c
static void on_handshake(void *context, Handshake *packet) { /* ... */ }

Packets_HandshakingServerbound_visitor visitor = { &context, on_handshake };
if (Packets_HandshakingServerbound_dispatch(id, &reader, &visitor)) { /* known id; check the reader */ }
```

`dispatch` reads the packet with the id and calls its callback (`NULL` ignores it) when the reader hasn't failed; it
returns false for ids it doesn't know. `Packets_..._FOR_EACH(X)` calls `X(Type, id)` for every packet, for code that
treats them alike. Registries of text ids take `const char *` ids. Packets with parameters aren't in a registry.

## Runtime

`formatstudio.h` documents the runtime: `fs_arena`, `fs_reader`, `fs_writer` and their `fs_read_*` and `fs_write_*`
functions. Integers are read byte by byte, so the code doesn't depend on the machine's byte order. Counts read from the
wire are checked against the remaining bytes before anything is allocated. The sources are in
`src/FormatStudio.Runtime.C`; turn `includeRuntime` off when several targets share one copy. Plain `malloc`, `realloc`
and `calloc` are the only library calls besides `string.h`, `stdio.h` (for error messages) and `stdarg.h`.

Strings with `validateStrings: false` are taken as they are, so invalid UTF-8 survives a round trip; ASCII bytes above
0x7F become U+FFFD. Lengths with `max` count UTF-16 code units, like the other generators.

## Native types and bindings

Native types and [bindings](codegen.md#binding-definitions-to-existing-types) take their code for the generator `c`.
The templates know `{{reader}}` and `{{writer}}` (pointers), `{{value}}` (an expression of the type, so `&({{value}})`
passes it by pointer), `{{namespace}}` (the target's `prefix`) and `{{runtime}}` (the path of the runtime header as the
files in `natives/` include it). Header files among a type's `files` are included by the generated code that uses it;
all its files are written to `natives/`, and its `.c` files need to be compiled. The `minecraft` library's `nbt` type has
C code (`NbtCodec`: the tag as raw bytes).

## Checking the code

`FormatStudio.Testing` compiles a C target with `cc`, `gcc` or `clang` (`FORMAT_STUDIO_CC`, `CC` or the PATH) as C11
with `-Wall -Wextra -Wpedantic -Werror`, and checks it against the simulator like the other generators: see
[checking generated code](codegen.md#checking-generated-code) and [testing](testing.md#generated-code).

```csharp
var c = project.Settings.Codegen.Single(t => t.Name == "c");
Assert.Empty(GeneratedCodeVerifier.CheckCAgainstSimulator(project, c, CToolchain.Find()!, iterations: 5));
```

## Not supported

- Everything that [no generator supports](codegen.md#not-supported-by-any-generator).
- Native types with type arguments (`zlib(Chunk)`): the generator has no functions to pass on.
- Text concatenation in expressions (`"a" + name`), and comparing optional or conditional strings.
- Member access on an optional or conditional struct in expressions (`maybe.x`).
- Bindings and native types that only have a `codec` (for generators that compose codecs): they need `read` and `write` code.
