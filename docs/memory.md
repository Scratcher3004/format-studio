# Memory layouts: `java-memory` and `glsl`

The other generators read and write a stream. These two lay definitions out as memory, where every value has a fixed
size and lies at a fixed offset, so that code can read and write it in place: buffers shared with a GPU, push constants,
memory-mapped files, native structs.

```yaml
codegen:
  - name: java
    generator: java-memory
    output: generated/java
    options: { package: com.example.gpu }
  - name: glsl
    generator: glsl
    output: generated/glsl
    options: { file: layouts.glsl }
```

## Layouts

The fields of a struct lie one after the other, as on the wire; nothing is moved or padded on its own. A layout can
hold:

- fixed width numbers and `bool`, in the project's byte order or their own (`u32be`)
- enums with a fixed width integer type (`type: u32`, or `as:` at the use)
- other structs, and aliases of everything listed here
- fixed arrays (`f32[16]`, also nested: `f32[4][3]` is 3 arrays of 4) and `bytes[16]`
- `const` fields of numbers, bools and enums, e.g. padding (`{name: pad, type: u32, const: 0}`)
- as the last field, a runtime array `T[eof]`: as many elements as there is room for

The 24 and 40 bit integers (`u24`, `i24`, `u40`, `i40`) are an error too: they have no aligned memory layout. So is an `align` field: a memory layout has no padding of its own, declare it as a field (`u8[4]`) instead. The [bit region](dsl.md#bit-regions) constructs (`bit`, `{uint: n}`, `{int: n}`, `{bitvar: g}`, `{bits: T}`, arrays with a `total`, `weight`, `virtual` fields) are rejected, too: a definition that uses one is reported as an error ("has the type uint(3), which has no fixed size") and left out, in `java-memory` and in `glsl`, as the bits of a region have no byte layout.

Everything whose size depends on the data is an error: variable length integers, strings, `T?`, maps, arrays with a
length prefix or expression, `if`, `computed`, variants. So are bit fields, struct parameters, native types, bindings
and library definitions; `skipCodegen` leaves such definitions out of a target.

## Java (`java-memory`)

Needs Java 22 or newer (`java.lang.foreign`), no runtime library. One final class per struct with static methods; `at`
is the byte of the segment at which the struct starts, so no objects are created per value.

```java
MemorySegment memory = arena.allocate(Chunk.sizeOf(count), Chunk.ALIGNMENT);
Chunk.writeConstants(memory, 0);                      // const fields, e.g. padding
Chunk.operation(memory, 0, Operation.subtract);       // setter
float scale = Chunk.scale(memory, 0);                 // getter
Chunk.putWeights(memory, 0, weights, 0);              // an array field as a whole
Chunk.putHeights(memory, 0, heights, 0, count);       // the first count elements of the runtime array
long pair = Chunk.pair(0, 1);                         // where a nested struct (element) starts
Pair.x(memory, pair, 5);
```

| Member | |
|---|---|
| `SIZE`, `ALIGNMENT` | Bytes of the struct (before its runtime array), and what std430 wants offsets of it to be a multiple of |
| `OFFSET_<FIELD>`, `COUNT_<FIELD>` | Where a field starts; the elements of an array field (all dimensions) |
| `STRIDE_<FIELD>`, `sizeOf(count)` | Bytes per element of the runtime array; bytes of a struct with `count` elements |
| `field(memory, at[, index…])`, `field(memory, at[, index…], value)` | One value; there are no setters for `const` fields |
| `field(at[, index…])` | The offset of a nested struct |
| `putField`, `readField` | Copies between a Java array and a whole array field (or the first `count` elements of the runtime array); not for `bool` and closed enums |
| `writeConstants(memory, at)` | The `const` fields, also those of nested structs (not of structs in a runtime array) |

Fields named like a generated method (`sizeOf`, `writeConstants`, `u8`, `u16`, `u32`) or a Java keyword get a `_`.
Enums are Java enums with `value` and `fromValue`; flags and `allowUnknown` enums are classes of constants. `f16` is a
`float`. Options: `package`, and `unsigned`: `widen` (default; `u8`/`u16` are `int`, `u32` is `long`, values which don't
fit are rejected) or `signed` (the type of the same size, keeping the bits). Bulk copies always carry the signed type of
the same size. Segments needn't be aligned.

## GLSL (`glsl`)

One file with all declarations (option `file`), to be included or inserted right after `#version`: the `#extension`
lines for 8, 16 and 64 bit types, enum constants (`Operation_subtract`; members holding an enum have its integer type), the structs in dependency order, and
`<Name>_SIZE` and `<Name>_OFFSET_<field>` constants.

GLSL has no struct with a runtime array, so such a definition becomes a macro with the members of a buffer block, with
`<Name>_HEADER_SIZE` and `<Name>_STRIDE_<field>`:

```glsl
layout(std430, set = 0, binding = 0) readonly buffer Chunks { Chunk_MEMBERS };
layout(push_constant) uniform Constants { LayerConstants constants; };       // a generated struct as push constants
```

The layouts have to be the same in std430 as in memory: every member at a multiple of its alignment (the size of its
widest number), and the size of every struct a multiple of its alignment. std430 would pad on its own; the generator
reports where padding is missing and how much, so that the definition, which also drives the other side, says where it
goes. `bool` (4 bytes in GLSL) and big endian numbers are errors. Fields with names GLSL reserves get a `_`.

The device still needs the features of the types used, e.g. `shaderInt8` and `storageBuffer8BitAccess` for `u8`.

## Checking

```sh
format-studio generate --check     # fails when committed output is not up to date; writes nothing
```

`FormatStudio.Testing` checks the output in tests of a project:

```csharp
MemoryLayoutVerifier.CheckJavaAgainstSimulator(project, javaTarget, JavaToolchain.Find()!, iterations: 20);
MemoryLayoutVerifier.CheckGlsl(project, glslTarget, GlslToolchain.Find()!);   // glslc or glslangValidator
```

The first reads the simulator's bytes of random values with the generated getters and writes them with the setters and
bulk copies; the second compiles a shader with a buffer of every struct and compares the offsets and array strides in
the SPIR-V with the layouts. Both return one message per failure. `FORMAT_STUDIO_JDK` and `FORMAT_STUDIO_GLSLC` name the
tools when they are not on the `PATH`.
