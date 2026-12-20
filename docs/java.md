# Java generator

`java-stream` generates Java 8+ classes that read from an `InputStream` and write to an `OutputStream`.

```yaml
codegen:
  - name: java
    generator: java-stream
    output: generated/java       # inside the project folder
    options:
      package: com.example.protocol
```

| Option | Default | |
|---|---|---|
| `package` | `generated` | Package of the generated classes |
| `registry` | `Packets` | Class with the packet id dispatch |
| `unsigned` | `widen` | How unsigned integers are represented, see below |
| `collections` | `list` | `list`: arrays are `java.util.List`s; `array`: Java arrays (`int[]`, `Item[]`) |
| `records` | `false` | Structs and packets become `record`s (Java 16+) instead of classes with public fields |
| `validateRanges` | `false` | Check `min`/`max` of numeric fields when reading |
| `validateStrings` | `true` | Reject invalid UTF-8 or ASCII, and padding or fill with `check: strict` |
| `includeRuntime` | `true` | Write the runtime's sources into the output |
| `runtimePackage` | `formatstudio.runtime` | Package of the runtime the generated code uses |

Definitions that are written by hand are skipped with `skipCodegen` in the definition, see
[code generation](codegen.md#skipping-definitions), which also describes what all generators share.

```java
FormatReader reader = new FormatReader(socket.getInputStream());
Handshake handshake = Handshake.read(reader);

ByteArrayOutputStream buffer = new ByteArrayOutputStream();
handshake.write(new FormatWriter(buffer));
```

- Structs and packets become `final class`es with public fields, `static read(FormatReader)` and
  `write(FormatWriter)`. Packets implement `FormatPacket` (`ID`, `packetId()`), or with a text id `FormatTextPacket`
  (`String ID`, `String packetId()`).
- With `records`, structs and packets are `record`s whose components are the stored fields, in order (computed and
  const fields and `align` fields aren't components), with the same `read`/`write` methods. Expressions read fields through the
  accessors (`point.x()`), also those of types skipped with `skipCodegen`, which must be records then. Fields named
  like a method of `Object` or `packetId` get a `Value` suffix. The output needs Java 16.
- Signed integers use the Java type of their size (`i8` → `byte`, `i16` → `short`, `i32`/`varint32`/`zigzag32` →
  `int`, 64-bit → `long`). The 24 bit integers `u24` and `i24` are `int` and the 40 bit integers `u40` and `i40` are `long`:
  they fit the signed type, so they are always positive when unsigned and the option `unsigned` doesn't change them
  (`readU24LE()`, `writeI40BE(long)`, ... of the runtime). `f16`/`f32` are `float`, `f64` is `double`, `uuid` is `java.util.UUID`, strings are `String`, bytes
  and NBT are `byte[]`.
- Arrays are `java.util.List`s or, with `collections: array`, Java arrays. Maps are always lists of `Map.Entry`
  (keeping order and duplicates). Optional and conditional values use the boxed types (`Integer`, ...) and `null`
  when absent.
- Enums become Java `enum`s with the wire `value` and `fromValue(...)`, which throws for unknown values. Flags enums
  and enums with `allowUnknown` become classes of constants and their values are plain numbers. Both use the Java
  type of the enum's `type` (a `u8` enum is `int` with `widen`, `byte` otherwise; a `zigzag32` enum is `int`), also
  when the wire type is changed with `as`. The same goes for the `value` of a variant's `Case` enum.
- Variants are classes with `kind` (the tag enum, or a nested `Case` enum with `value` or `tag`), one field per case
  and `ofCase(...)` factories; `read(reader, kind)` and `writeContent` are for external tags.
- The registry has `read(id, reader)` (returns the packet, or `null` for unknown ids), `dispatch(id, reader, visitor)`,
  `nameOf(id)` and `ids()`. Packet ids must fit an `int`. A registry of text ids takes and returns `String` ids, its
  packets are `FormatTextPacket`s and its visitor a `FormatTextPacketVisitor`. With [protocols](dsl.md#protocols) each protocol is a
  nested class with these methods: `Packets.LoginServerbound.read(id, reader)`.
- Names that are Java keywords get a `_` suffix; fields named `ID` or `kind` (and enum members named `value` or `tag`)
  are renamed so they don't clash with the generated members. A variant named `Case` with a nested `Case` enum is the
  class `CaseType` (with a warning), and other definitions named `Case` are written with their package.

## Unsigned integers

Java has no unsigned integer types. The option `unsigned` chooses how `u8`, `u16`, `u32`, `varuint32`, `u64` and
`varuint64` are represented:

| `unsigned` | `u8` | `u16` | `u32`, `varuint32` | `u64`, `varuint64` | |
|---|---|---|---|---|---|
| `widen` | `int` | `int` | `long` | `long` | Values stay positive. 64-bit values have no wider type: they keep their bits, and every such field gets a warning |
| `signed` | `byte` | `short` | `int` | `long` | Same size, same bits: values above the signed range are negative (`Byte.toUnsignedInt`, `Integer.toUnsignedLong`, `Long.compareUnsigned` convert) |
| `checked` | `byte` | `short` | `int` | `long` | Like `signed`, but values above the signed range are rejected with a `FormatDataException` when reading and when writing |

Expressions (conditions, computed fields, lengths) always use the unsigned value. With `checked`, enum members and
variant tags above the signed range are an error, and computed values (e.g. a `u8` count of 200 elements) that don't
fit are rejected when writing.

## Bit regions

A [bit region](dsl.md#bit-regions) is read and written with `FormatBitReader` and `FormatBitWriter`, which the field's code
creates around the byte reader or writer: the reader pulls whole bytes only when it needs them (so it works over a stream of
unknown length), and when the region ends it reads (and with `check: strict` checks) the padding, so the byte reader ends
exactly after it. The writer sends complete bytes on as it goes and writes the padding last.

| Format | Java |
|---|---|
| `bit` | `boolean` |
| `{uint: n}`, `{int: n}`, `{bitvar: g}` | `int` when every value fits (up to 31 bits for `uint`, 32 for `int`, `max` up to 31 for `bitvar`), else `long`; a width given by an expression is a `long`. A 64-bit `uint` keeps its bits in a `long`, as `u64` does (`unsigned` handles the warning and `checked` the sign like for `u64`) |
| `{uint: n, excess: k}` | the value without the bias (`int` when its range fits) |
| `{bits: T}` | `T`'s type |
| `{array: T, total: n}` | a `List<T>` or array like other arrays |

A struct or variant made of bits (it is only used inside a region) has `read(FormatBitReader reader, ...params)` and
`write(FormatBitWriter writer, ...params)` and is **not** a `FormatSerializable`, nor does it get a codec in the
[netty](netty.md) output. The options `unsigned`, `collections`, `records`, `validateRanges` and `validateStrings` work as
for other types (`validateStrings` also decides whether strict padding is checked).

An array with a `total` is read element by element until the weights add up to the total: a struct or variant with `weight:` has
an instance method `long weight()` (a bit weighs 1), and the reader fails when an element goes past the total, when an element
reads nothing and weighs 0, when a weight is negative or above `Integer.MAX_VALUE` (like in the simulator), or when the number of elements reaches `maxCount()`. The writer fails when the elements don't add up
to the total, or one follows after it was reached. A weight uses the struct's own fields (conditional fields that are absent count
as 0 like everywhere in expressions); computed and `virtual` fields are replaced by their expressions, so the weight of a value
read from non-canonical data is that of the expression, not of the value that was on the wire. `virtual` fields are
calculated and can be used in expressions, but are neither stored nor written. With `records`, a field named `weight` of a struct that has a `weight:`
gets a `Value` suffix, as the name is reserved for the method; other structs keep the name. A `const` field may have a bit type, too.

## Runtime

With `includeRuntime` the runtime's sources (`FormatReader`, `FormatWriter`, `FormatBitReader`, `FormatBitWriter`, `FormatSerializable`, `FormatPacket`,
`FormatPacketVisitor`, `FormatTextPacket`, `FormatTextPacketVisitor`, `FormatDataException`) are written into the output, in `runtimePackage`, so the output compiles
on its own. Turn it off when several targets share one copy of the runtime. The sources are in
`src/FormatStudio.Runtime.Java`.

`FormatReader` reads from a stream of unknown length (counts are then checked against `maxCount()`, 16M by default,
and `eof` lengths read until the stream ends) or from a byte array or a stream with a known length (counts are checked
against the remaining bytes). Wrap unbuffered streams in `BufferedInputStream` / `BufferedOutputStream`. Malformed
data throws `FormatDataException`, an `IOException`. For `align` fields, `FormatReader` has `position()` and `align(start, to, pattern, strict, max)`
and `FormatWriter` has `written()` and `align(start, to, pattern, max)`: `start` is the position noted at the start of the struct or
of the `from` field, `max` is -1 for no limit.

The checksum of `crc32` in computed fields is `java.util.zip.CRC32` (nothing is needed in the runtime); its value is a `long`. In a `u32`
field it is cast like every computed value: it is a `long` with `widen`, and an `int` with `signed` (checksums above 2^31 are negative then,
like every `u32`), and with `checked` a checksum above 2^31 is rejected when writing or reading like any `u32` above that.

## Not supported

- Everything that [no generator supports](codegen.md#not-supported-by-any-generator).
- Packet ids outside the `int` range.
- With `widen` (the default), 64-bit unsigned values above `Long.MAX_VALUE` are negative `long`s (each such field is
  reported as a warning); fixed-point values with a 64-bit unsigned base above that are read as negative numbers.
- With `checked`, enum members and variant tags above the signed range of their type.
- With `collections: array`, arrays of maps (Java can't create arrays of generic types).
- Maps as `java.util.Map`: they are lists of entries, which keep order and duplicate keys.
- Reading or writing NBT as a tree: NBT values are the raw bytes.
