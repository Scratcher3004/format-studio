# C# generators

Two generators produce the same types and differ in what they read from and write to:

| Generator | Reader / writer | Use for |
|---|---|---|
| `csharp` | `ref struct FormatReader` over `ReadOnlySpan<byte>`, `ref struct FormatWriter` over `IBufferWriter<byte>` | Whole messages in memory; no allocations besides the values |
| `csharp-stream` | `FormatStreamReader` / `FormatStreamWriter` classes over a `System.IO.Stream` | Network and file streams, without buffering whole messages |

```yaml
codegen:
  - name: csharp
    generator: csharp            # or csharp-stream
    output: generated/csharp     # inside the project folder
    options:
      namespace: My.Protocol
      registry: Packets
```

Options: `namespace`, `registry` (static class with the packet id dispatch), `validateRanges`, `validateEnums` (reject
values that are not members, except for flags enums and enums with `allowUnknown`), `validateStrings` (on by default:
reject invalid UTF-8, and padding or fill with `check: strict`), and the runtime names below.
Definitions written by hand are skipped with `skipCodegen` in the definition (see
[code generation](codegen.md#skipping-definitions), which also describes what all generators share).

- Structs become `partial struct`s with public fields and `static Read(reader)` / `Write(writer)` (by `ref` for
  spans); types that contain themselves by value become `sealed partial class`es.
- Packets implement the packet interface with `static uint PacketId`; `<registry>.Dispatch(id, reader, ref visitor)`
  switches over the ids without boxing. Packets with a text id implement the text packet interface
  (`static string PacketId`, `const string Id`), and their registry takes `string` ids and a text visitor. With [protocols](dsl.md#protocols) each protocol is a nested class with the
  same members: `Packets.LoginServerbound.Dispatch(id, ref reader, ref visitor)`, `NameOf(id)`, `Ids`.
- Variants are tagged structs: `Kind` (the tag enum, or a nested `Case` enum), one field per case,
  `FromCase(...)` factories, `Read(reader, kind)` / `WriteContent` for external tags. With string tags the `Case`
  values are the case indexes, and `CaseOf(tag)` / `TagOf(kind)` convert.
- Fields and cases named like a generated member get a `Value` suffix (a factory too, when a case's field has its
  name). A definition named like a member of its own type (`Read`, `Write`; `Id`, `PacketId` of packets; `Kind`,
  `Case`, `WriteContent`, `CaseOf`, `TagOf`, `From<case>` of variants) gets a `Type` suffix, with a warning: struct
  `Read` is `ReadType`. A definition named `Case` used inside a variant is written with its namespace, so the nested
  enum doesn't hide it.
- Arrays with `until` are read element by element until the condition holds for the last one read.
- Aliases are inlined, computed and const fields are not exposed, conditional fields are nullable.
- Counts are checked against the remaining bytes and `maxItems` before allocating. A `FormatStreamReader` over a
  stream of unknown length (not seekable, or `length: -1`) checks counts against `MaxCount` (16M) instead, and `eof`
  lengths read until the stream ends.
- NBT is kept as raw bytes (`byte[]`).
- `u24` and `i24` are `uint` and `int`, `u40` and `i40` are `ulong` and `long` (the runtime's `ReadU24LE`, `WriteI40BE`, ...).

## Bit regions

A [bit region](dsl.md#bit-regions) is read and written with `FormatBitReader` and `FormatBitWriter` (`csharp`, `ref struct`s) or
`FormatStreamBitReader` and `FormatStreamBitWriter` (`csharp-stream`, classes), which the field's code creates around the byte
reader or writer. The reader takes whole bytes only when it needs them (so it also works over a stream of unknown length), and when the region
ends it reads (and with `check: strict` checks) the padding, so that the byte reader ends exactly after the region. The writer sends complete
bytes on as it goes and writes the padding last.

A `ref struct` can't hold a `ref` to another one, so the span bit reader and writer work on a *copy* of the `FormatReader` / `FormatWriter`
and the original is not moved until the region ends. The generated code skips the bytes the region took, and nothing else may use the original
reader or writer in between:

```csharp
var __bits = new FormatBitReader(ref reader);
T __value = T.Read(ref __bits, ...);
reader.Skip(__bits.Finish(180, true, true));    // fill, always, strict; returns the bytes the region took
```

```csharp
var __bits = new FormatBitWriter(ref writer);
this.value.Write(ref __bits, ...);
writer.AddWritten(__bits.Finish(180, true));
```

The stream variants take the stream reader or writer itself (`new FormatStreamBitReader(reader)`; `Finish` returns nothing).

| Format | C# |
|---|---|
| `bit` | `bool` |
| `{uint: n}` | `uint` for a width up to 32, else `ulong`; a width given by an expression is a `ulong` |
| `{int: n}` | `int` for a width up to 32, else `long`; a width given by an expression is a `long` |
| `{uint: n, excess: k}` | the value without the bias: `int` when its range fits, else `long` |
| `{bitvar: g}` | `uint` when `max` is at most 32 bits (the default), else `ulong` |
| `{bits: T}` | `T`'s type |
| `{array: T, total: n}` | `T[]` like other arrays |

A struct or variant made of bits (it is only used inside a region) has `Read(ref FormatBitReader reader, ...params)` and
`Write(ref FormatBitWriter writer, ...params)` (stream: `Read(FormatStreamBitReader reader, ...)`, `Write(FormatStreamBitWriter writer, ...)`)
and does **not** implement `IFormatSerializable`. A variant with a bit tag has a `Case` enum whose underlying type is `uint` (or `ulong`).
`validateRanges` and `validateStrings` (which also decides whether the padding is checked strictly) work as for other types.

An array with a `total` is read element by element until the weights add up to the total. A struct or variant with `weight:` has
`public readonly long Weight()` (a bit weighs 1), and the reader fails when an element goes past the total, when an element reads nothing and
weighs 0, when a weight is negative or above `int.MaxValue` (like in the simulator), or when the number of elements reaches `MaxCount`.
The writer fails when the elements don't add up to the total, or one follows after it was reached. A member called `Weight` of a type with
a `Weight()` method is renamed `WeightValue`; other types keep the name. `virtual` fields are calculated and can be used in expressions, but are
neither stored nor written.

The options `bitReader` and `bitWriter` (advanced) name the runtime types of a custom runtime; they default to the ones above.

## Runtime

The generated code calls a small runtime, `FormatStudio.Runtime` (no dependencies; reference the project or copy its
files):

| Option | `csharp` | `csharp-stream` | |
|---|---|---|---|
| `runtimeNamespace` | `FormatStudio.Runtime` | `FormatStudio.Runtime` | |
| `reader` | `FormatReader` | `FormatStreamReader` | |
| `writer` | `FormatWriter` | `FormatStreamWriter` | |
| `serializableInterface` | `IFormatSerializable` | `IFormatStreamSerializable` | `static abstract T Read(reader)`, `void Write(writer)` |
| `packetInterface` | `IFormatPacket` | `IFormatStreamPacket` | adds `static abstract uint PacketId` |
| `visitorInterface` | `IFormatPacketVisitor` | `IFormatStreamPacketVisitor` | `void Visit<T>(ref T packet) where T : packet interface` |
| `textPacketInterface` | `IFormatTextPacket` | `IFormatStreamTextPacket` | for packets with text ids: adds `static abstract string PacketId` |
| `textVisitorInterface` | `IFormatTextPacketVisitor` | `IFormatStreamTextPacketVisitor` | `void Visit<T>(ref T packet) where T : text packet interface` |
| `exception` | `FormatDataException` | `FormatDataException` | thrown for malformed data |

To use your own runtime, set these options to its type names. It needs the same methods as the default reader and
writer: `Read<Kind>()` / `Write<Kind>(value)` for every primitive (`U8`, `I16LE`, `U32BE`, `VarUInt32`, `ZigZag64`,
`UuidLE`, `F16LE` (as `System.Half`), `F64BE`, ...), `ReadUtf8(count, strict)`, `ReadUtf8Zero(strict)`, `ReadBytes(count)`,
`Slice(length)`, `CheckCount(count, minElementSize, max)`, `Utf8Length(text)`, for padded strings
`ReadUtf8Padded(count, pad, strict)`, `ReadUtf8Terminated(count, strict, checkPadding)` and
`WriteUtf8Padded(text, count, pad)`, for filled sized values `SkipFill(pattern, check)` and `WriteFill(pattern, count)`, for `align` fields
`Position` (readers; `Written` for writers) and `Align(start, to, fill, strict, max)` (readers) / `Align(start, to, fill, max)` (writers), where `start` is
the position noted at the start of the struct or of the `from` field and `max` is -1 for no limit. For `sizeof` and `crc32` of computed fields the writer
is created over an `ArrayBufferWriter<byte>` (spans) or a `MemoryStream` (streams) and the checksum is `FormatCrc32.Compute(ReadOnlySpan<byte>)`
returning a `uint`, a static class in `runtimeNamespace`. For `eof` lengths, span readers
need `Remaining`; stream readers need `AtEnd`, `ReadToEnd()` and `ReadUtf8ToEnd(strict)`. `strict` is true when `validateStrings` is on
and rejects invalid UTF-8 with the exception type. For bit regions the runtime needs the bit reader and writer types of the
options `bitReader` and `bitWriter`: constructors over the reader and writer, `ReadBit`, `ReadBits(width)`, `ReadSignedBits(width)`,
`ReadBitVar(group, maxBits)`, `CheckCount(count, minElementSize, max)`, `Finish(fill, always, strict)` for readers and `WriteBit`,
`WriteBits(value, width)`, `WriteSignedBits(value, width)`, `WriteBitVar(value, group, maxBits)`, `Finish(fill, always)` for writers; for spans
`Finish` returns the number of bytes the region took, which the generated code passes to the reader's `Skip(count)` and the writer's `AddWritten(count)`.

ASCII and Latin-1 strings use the same methods with `String` for `Utf8` and a `FormatEncoding` (`Ascii`, `Latin1`)
before `strict` when reading and last when writing: `ReadString(count, encoding, strict)`, `ReadStringZero`,
`ReadStringPadded`, `ReadStringTerminated`, `ReadStringToEnd`, `WriteString(text, encoding)`, `WriteStringZero`,
`WriteStringPadded` and `ByteLength(text, encoding)`. Writing a character the encoding doesn't have throws; so does
reading a byte above 0x7F as ASCII when `strict`.

## Checking generated code

See [code generation](codegen.md#checking-generated-code): `GeneratedCodeVerifier.CheckAgainstSimulator` compiles a
`csharp` or `csharp-stream` target with Roslyn and compares it byte for byte with the simulator.

## Not supported

- Everything that [no generator supports](codegen.md#not-supported-by-any-generator).
- Packet ids outside the `uint` range (negative ids).
- `csharp` (spans): reading from a stream; the whole message must be in memory. Use `csharp-stream` for streams.
- `csharp-stream`: reading without allocating; values are read through a small buffer, and `sized` values are
  written to a temporary buffer to learn their length.
