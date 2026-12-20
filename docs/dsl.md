# Projects and DSL

## Projects

A project is a folder with a `<name>.fstudio.yaml` file and one YAML file per type (packet, struct, enum, variant,
alias or bit field), so that changes are easy to review and diff.

```yaml
name: java-protocol
description: Sample project
version: "765"
defaults:
  endian: big            # little | big: default byte order of fixed-width numbers
  length: varint32       # prefix type of strings, bytes, arrays and maps without an explicit length
  string: utf8           # utf8 | mutf8 | ascii | latin1 | utf16le | utf16be
  check: warn            # ignore | warn | strict: padding of padded strings that wouldn't re-encode the same
  nbt: java-network      # arguments of a native type, here the NBT flavor: java | java-network | bedrock | bedrock-network
                         # (no default; needed when nbt is used without one)
dependencies: [minecraft]   # libraries; nbt comes from the minecraft library (see libraries.md)
sources:                 # globs; a type in a later glob replaces the one with the same name in an earlier glob
  - imported/**/*.yaml
  - overrides/**/*.yaml
tests:                   # test cases, run by "format-studio test" (see testing.md; 'samples' is the old name)
  - tests/**/*.yaml
import:                  # importer settings, see "Mojang importer"
  mojang: { schema: ..., output: imported }
dependencies:            # libraries the project uses, see libraries.md
  - library: geo
    version: "1.2.0"
libraries: [libraries]   # folders with .fslib packages (the default)
protocols:               # optional: separate packet id spaces, see "Protocols"
  - name: LoginServerbound
    groups: [login, serverbound]
codegen:                 # code generation targets: csharp, csharp-stream, java-stream, c, java-memory, glsl (see codegen.md)
  - name: csharp
    generator: csharp
    output: generated/csharp   # inside the project folder
    options: { namespace: My.Namespace, registry: Packets }
```

A library project (`kind: library`) holds definitions for other projects; see [libraries](libraries.md).

### Protocols

Many formats reuse packet ids: in the Minecraft protocol, id 0 is a different packet in every state and direction.
`protocols` splits the packets into id spaces of their own. A protocol's packets are those in all of its `groups`,
so a packet may belong to several protocols (e.g. one listing only `[status]`).

```yaml
protocols:
  - name: HandshakingServerbound     # an identifier; becomes a class name in generated code
    groups: [handshaking, serverbound]
    doc: The first packet of every connection.
  - name: PlayClientbound
    groups: [play, clientbound]
```

In the web UI, the *Protocols* page edits them (and suggests one protocol per group set of the packets). With
protocols, ids only have to be unique within each protocol, code generation writes a registry per protocol
(see [code generation](codegen.md)), and `identify` / `decode-packet` take `--protocol <name>`. Packets in no
protocol and protocols without packets are reported as warnings. Without protocols, ids must be unique among packets
with the same groups, and the single registry dispatches the first of the packets sharing an id.

## Definitions

Each file holds one definition. The key naming the kind carries the name; `title` and `doc` are allowed everywhere (on
definitions, fields, enum members, variant cases and bit field members). `doc` is markdown. The generated [documentation](docs.md)
says the `doc` about a definition, or its `title` when it has no `doc`; the first sentence of a definition's `doc` is its summary
in an index. Keep in `doc` what the tables cannot derive: offset, size, conditions and ranges are worked out from the types.
`skipCodegen: true` (or a list of codegen targets and generators) leaves a definition out of the generated code, e.g.
because it is written by hand; see [code generation](codegen.md#skipping-definitions). A `bind` file binds a
definition to an existing type of the generated code instead (see [code generation](codegen.md#binding-definitions-to-existing-types)).
Names are identifiers (`[A-Za-z_][A-Za-z0-9_]*`).

```yaml
packet: Particle                # or "struct:" for a type without id
id: 0x27                        # or a text id: "mod:particle" (quoted, or anything that isn't an integer)
groups: [play, clientbound]     # free-form; ids must be unique per group set (or per protocol)
fields:
  - particleId: varint32        # short form: "- name: type"
  - name: data                  # long form
    type: ParticleData
    tag: particleId             # the variant's tag is the value of an earlier field
  - name: count
    type: varint32
    computed: len(matches)      # calculated when encoding
  - name: matches
    type: CommandMatch[count]   # length from an expression
    maxItems: 1000
  - name: tooltip
    type: string
    if: hasTooltip              # present only if the expression is true (no presence byte)
  - name: version
    type: u8
    const: 3                    # always this value
```

A packet's id is an integer or a text, e.g. a channel name such as `mod:move` for payloads that are dispatched by name.
A plain integer is an integer id; a quoted value (`"39"`) or anything else is a text id. The packets of one registry
(a protocol, or the project without protocols) have either integer or text ids, not both. Text ids are names for
dispatching only: a [packet case](testing.md#packet-cases) holds an integer id, so packets with text ids are tested
as types.

Integers (ids, enum values, variant tags, `const`, `default`, `min`, `max`) may be written in decimal (`39`), hex
(`0x27`) or binary (`0b100111`), optionally with a sign. The writer keeps the form of each value, and the builder shows
it the same way.

Field keys: `name`, `type`, `title`, `doc`, `if`, `const`, `computed`, `verify`, `virtual`, `default`, `min`, `max`, `minLength`,
`maxLength`, `minItems`, `maxItems`, `pattern`, plus the type shortcuts `length`, `as`, `tag`, `encoding`, `pad` and
`check`, which apply to the field's type. `minLength`/`maxLength` are hints for random values and the editor (encoding
only warns); a string type's `max` is a limit the data must keep.
A struct also has `params` and `weight`, and a variant case `weight` (see [Bit regions](#bit-regions)); `virtual` marks a computed
field that is not on the wire.

```yaml
enum: GameMode
type: zigzag32          # default wire type; a use site can change it with "as"
flags: false
allowUnknown: true      # unknown values are kept, not reported
values:
  survival: 0
  creative: 1
  adventure: {value: 2, doc: Can't break blocks.}

variant: ParticleData   # tagged union
tag: varuint32          # tag read before the value; a primitive, a string type or {type: SomeEnum, as: u8}
cases:                  # without "tag:" the field using the variant must give one
  - name: block
    tag: 2              # a number, an enum member name when the tag is an enum, or the text for string tags
    type: varint32
  - name: none
    tag: 3              # no type: the case has no data

variant: PositionSource # string tags, e.g. registry names
tag: string             # a string type or an alias of one
cases:
  - {name: block, tag: "minecraft:block", type: BlockPos}
  - {name: entity, tag: "minecraft:entity", type: EntitySource}

alias: Identifier
type: {string: utf8, length: u16}

bitfield: Position      # first member in the most significant bits (lsbFirst: true for the reverse)
type: i64
fields:
  - {name: x, bits: 26, signed: true}
  - {name: z, bits: 26, signed: true}
  - {name: y, bits: 12, signed: true, title: Height, doc: Block height.}   # title and doc are shown in the documentation
```

### Types

| Short form | Meaning |
|---|---|
| `bool`, `u8`, `i8`, `u16`…`i64`, `f16`, `f32`, `f64` | Fixed width; add `le`/`be` to override the project byte order (`u16be`); `f16` is IEEE half precision |
| `u24`, `i24`, `u40`, `i40` | Fixed width integers of 3 and 5 bytes, with the same `le`/`be` suffixes (`u24be`); they can be used anywhere an integer type can: fields, `as`, enum and bit field types, `fixed`, length prefixes. Their JSON value is an integer, in `0..16777215`, `-8388608..8388607`, `0..1099511627775` and `-549755813888..549755813887`. A definition named like a primitive (`u24`, ...) is hidden by it |
| `varuint32`, `varuint64` | Unsigned LEB128 |
| `varint32`, `varint64` | Two's complement LEB128 (Java VarInt/VarLong) |
| `zigzag32`, `zigzag64` | Zigzag LEB128 (Bedrock "varint") |
| `uuid` | 16 bytes: two 64-bit halves, most significant first, in the byte order (`uuidle` for Bedrock) |
| `string` | Default encoding with the default length prefix |
| `bytes`, `bytes[16]`, `bytes[eof]` | Raw bytes (shown as hex) |
| `nbt`, `nbt(java)` | One NBT tag in the default or the given flavor (shown as SNBT); needs the `minecraft` library, see [native types](#native-types) |
| `Name` | Another definition |
| `T[]` | Array with the default length prefix |
| `T[4]`, `T[u16]`, `T[eof]`, `T[count * 2]` | Fixed count, prefix type, until the end, expression over earlier fields |
| `T?` | Presence byte (`bool`), then the value if present |
| `bit` | One bit (a boolean in JSON), only inside a [bit region](#bit-regions); `bit` is a reserved name, no definition can have it |

Mapping forms: `{array: T, length: L}`, `{string: mutf8, length: L}` (`length: zero` for zero-terminated),
`{bytes: L}`, `{map: {key: K, value: V}, length: L}`, `{optional: T}`, `{sized: T, length: L}` (a value inside a
length-delimited section), `{fixed: i32, fraction: 5}` (fixed point), `{nbt: java-network}`,
`{align: 4}` (padding, see Align), `{bits: T}`, `{uint: n}`, `{int: n}` and `{bitvar: g}` (bit regions and the types in them, see
[Bit regions](#bit-regions)), `{array: T, total: n}`, `{native: name, args: [a, b]}`, `{type: Enum, as: zigzag32}`, `{type: Variant, tag: "expression"}`. A length `L` is a number, a primitive (prefix),
`eof`, `zero`, `default` or an expression.

A string type's `max` is the most characters (UTF-16 code units, like Java's `String.length()`) it may have, checked
when decoding and encoding, in the simulator and in generated code. A length that is more bytes than `max` characters
can take (3 each in UTF-8, 1 in ASCII and Latin-1) is rejected before the string is read.

```yaml
alias: Identifier
type: {string: utf8, max: 32767}
# also inside other types: {array: {string: utf8, max: 16}}
```

A string with a fixed length or a length expression can be shorter than its field with `pad`:

| `pad` | Written | Read |
|---|---|---|
| `none` (default) | The string must take exactly the length | All bytes |
| `zero`, or one character such as `" "` | The string, then the pad character up to the length | Without the trailing pad characters |
| `terminated` | The string, then NULs up to the length (none when it fills the field); it can't contain NUL | Up to the first NUL, or the whole field; the rest is skipped |

```yaml
- {name: name, type: {string: ascii, length: 16, pad: terminated}}   # C char[16]
- {name: code, type: string, length: 8, pad: " "}                    # also as a field shortcut
```

Padding can hold bytes a writer wouldn't write there, such as garbage after a terminator, or a value can end with its
pad character, which is lost when read back. Such data doesn't re-encode to the same bytes. `check` (on the type, or
`defaults.check` for all) says what happens:

| `check` | Non-zero bytes after a terminator, when decoding | A value ending with its pad character, when encoding |
|---|---|---|
| `ignore` | Skipped | Simulator warning; generated code drops the character |
| `warn` (default) | Simulator warning with the offset; generated code skips them | Same as `ignore` |
| `strict` | Error, in the simulator and in generated code | Error, in the simulator and in generated code |

```yaml
- {name: name, type: {string: ascii, length: 16, pad: terminated, check: strict}}
```

Generated code checks strict padding unless the generator option
`validateStrings` is off. It supports UTF-8, ASCII and Latin-1 strings, with pad characters of one byte; with a C# or
Java target configured, validation warns about strings it can't generate. ASCII and Latin-1 are strict: a character
the encoding doesn't have can't be encoded, and a byte above 0x7F isn't ASCII. UTF-16 strings of a fixed length need an even number of bytes. When decoding, the padding shows as
a `padding` node under the string.

A `sized` value with a fixed length or a length expression can also be shorter than its region with `fill`: the value
is written, then the fill up to the length. When decoding, the bytes after the value must repeat the fill, under the
same `check` as padded strings (`warn` by default), and show as a `padding` node.

```yaml
# A length byte (0-7), up to 7 ASCII characters, zero padding: 8 bytes in all
- {name: name, type: {sized: {string: ascii, length: u8}, length: 8, fill: zero, check: strict}}
# A header in a 512-byte block
- {name: header, type: {sized: Header, length: 512, fill: zero}}
```

`fill` is `zero`, a byte (`255` or `0xff`), or `0x` and a pattern of several bytes (`0xdead`), repeated from the end of
the value. The value has to know its own length: one that reads to the end (an `eof` length) takes the fill too. A
value longer than its region can't be encoded.

`{array: Item, until: "index == 255"}` is a list without a count that ends with the first element for which the
condition is true; that element is part of the list (a sentinel such as Java's entity data terminator, or a
continuation bit as in `until: "!slot.more"`). The elements must be structs, and the condition uses their fields
(`_parent` is the struct holding the array). An external variant tag (`tag: "expression"`) whose cases have text tags
compares strings, e.g. a recipe type name stored before the recipe id.

### Align (padding to a multiple)

`{align: N}` is the type of a field that holds no value: it pads the data up to the next multiple of `N` bytes, like the
padding a C struct or a file format with 4-byte or 512-byte blocks has. It is only valid as the type of a struct field
(not as an array element, an optional, a map entry, the content of `sized`, an alias target, a variant case, a
parameter or a native type's argument), it can have an `if`, and it has no value in JSON, no member in generated
records and classes, and no default or random value. `const`, `computed`, `default`, `min` and the other value
modifiers can't be used on it, and expressions can't use it.

```yaml
struct: Record
fields:
  - id: u8
  - {name: pad, type: {align: 4}}      # 3 zero bytes after id, so that count starts at offset 4
  - count: u32
  - {name: pad2, type: {align: 512, from: count, fill: 0xff, check: strict, max: 600}}
```

| Key | Meaning |
|---|---|
| `align` | The multiple in bytes, 2 to 1048576. The padding is the bytes from the current position up to the next multiple (none if it already is one) |
| `from` | An earlier, unconditional field of the same struct that is not an align field: its start is where counting begins. Default: the start of the struct |
| `fill` | `zero` (default), a byte (`0xff`) or a pattern (`0xdead`), repeated from the start of the padding. Same grammar as the `fill` of `sized` |
| `check` | `ignore`, `warn` or `strict` (default `defaults.check`): what happens when decoding finds other bytes than the fill, as for padded strings and `sized` |
| `max` | The most bytes between the start (of the struct or `from`) and the padding; more is an error when encoding and decoding ("content is X bytes, but the region can have at most M") |

The padding counts distances from the start of the struct (or of the `from` field), never absolute offsets. A struct
inside a `sized` value, an array element or a sub-reader pads the same as it does at the start of a stream. When
decoding, the padding shows as a node named like the field, holding the padding bytes.

### Bit regions

Some formats pack values into bits instead of bytes: a 2-bit marker, a 3-bit palette index, a variable-length count in
groups of 3 bits. A **bit region** `{bits: T}` holds a value made only of such bit types, read and written most
significant bit first, starting at the current byte and ending at a byte boundary. Everything outside of it stays byte
based, and a region is a value like any other (its JSON value is that of `T`; it can be the type of a field, an alias,
the content of `sized`, ...).

> **Status:** the model, the DSL (reading, writing, the editor), the validator, the simulator (encode, decode, spans,
> test cases, fuzz), the [Java](java.md#bit-regions) generator (`java-stream`, also [netty](netty.md)) and the
> [C#](csharp.md#bit-regions) generators (`csharp`, `csharp-stream`) support bit regions. The C generator doesn't: it reports every
> definition that uses a bit construct as an error that names it, and generates the others (see [Bit regions](codegen.md#bit-regions)
> in the code generation chapter).

```yaml
alias: LightData                 # 4096 nibbles in groups ("runs"), then padding up to a whole byte
type:
  bits: {array: LightNode, total: 4096}
  fill: 0xb4                     # the padding bits are the leading bits of this byte, most significant first
  always: true                   # a whole padding byte even when the data already ends on a byte boundary
  check: strict

variant: LightNode               # a 2-bit tag, then the case; a run of "count" cells has the weight "count"
tag: {uint: 2}
cases:
  - {name: arbitrary, tag: 0, type: LightArbitrary, weight: count}
  - {name: repeat, tag: 1, type: LightRun, weight: count}

struct: LightRun                 # only bit types inside
fields:
  - {name: value, type: {uint: 4}}
  - {name: count, type: {bitvar: 3}, min: 1}
```

**Region keys**

| Key | Meaning |
|---|---|
| `bits` | The type inside: a bit type, or a struct, a variant or an array made of them. Regions don't nest |
| `fill` | The padding pattern, `zero` (default) or one byte (`0xb4`, `180`); a pattern of several bytes is an error. The padding is the top bits of it |
| `always` | `false` (default): no padding when the data ends on a byte boundary. `true`: then a whole byte of `fill` follows (the padding rule of `{fill: 0xb4, always: true}` is "a full `B4` byte when aligned, else the leading bits of `10110100`") |
| `check` | `ignore`, `warn` or `strict` (default `defaults.check`): what happens when decoding finds other padding bits than the fill |

The bytes after the padding belong to whatever surrounds the region, which can be a `sized` value: `{sized: {bits: T, fill: 0xb4,
always: true}, length: varint32}` is a region with a byte length in front that counts the padding. `order: lsb` (least
significant bit first) is reserved and not supported.

**Bit types** (only valid inside a region)

| Type | Meaning | JSON |
|---|---|---|
| `bit` | One bit | `true` or `false` |
| `{uint: n}` | Unsigned integer of `n` bits, 0 to 64. `n` is a number, or an expression over the struct's parameters and earlier fields (`{uint: width}`) | integer |
| `{int: n}` | Two's complement integer of `n` bits, 1 to 64 | integer |
| `{uint: n, excess: k}` | Biased: the bits hold the value plus `k`. `{uint: 3, excess: 4}` is -4 to 3. Only with `uint` | integer |
| `{bitvar: g}` | Variable length unsigned integer in groups of a continue bit and `g` data bits (1 to 7), least significant group first. `max: m` limits the bits of the value (default 32, at most 64) | integer |
| Structs, variants | Allowed when every field, tag and case is a bit type | as usual |
| Arrays | Allowed when the element is a bit type: `{array: T, length: n}` with a number or an expression, or `total` | list |

Where a width is given by an expression it can use parameters and earlier fields, also in array elements
(`{array: {uint: width}, length: count}`). Byte types, `bool`, strings, enums and the other byte forms are not bit
types; use `bit` for a flag and `uint` for numbers.

**Bit tags.** A variant can have a bit tag `tag: {uint: n}`, `n` a constant: the case tags are then numbers from 0 to
2^n - 1, and the variant is made of bits (it can only be used inside a region).

**Lists with a total.** `{array: T, total: n}` is a list without a count. Its elements follow until their *weights* add
up to `n` (a number, or an expression over parameters and earlier fields); the element that reaches the total is the
last one, and one that would go past it is an error. A list with a total of 0 is empty. The weight of an element comes
from the element type:

```yaml
struct: RleNode                  # a run of "count" cells (marker 0 and 1), or one (2) or two (3) cells
params: {width: u8}
weight: "marker < 2 ? count : (marker == 2 ? 1 : 2)"
fields:
  - {name: marker, type: {uint: 2}}
  - {name: count, type: {bitvar: 3}, if: "marker < 2", min: 1}
  - {name: index, type: {uint: width}}
```

`weight` is a key of a struct, and of a variant case (an expression over the fields of the case's payload struct, over
`value` for another payload type, constant for a case without payload). It uses the fields of the element, not its
parameters (generated structs don't keep them), and evaluates to a non-negative integer. A `bit` or another bit scalar
weighs 1. A struct in a list with a total needs a `weight`, and so does every case of a variant in one. `total` also
works for lists of bytes.

**Virtual fields.** A computed field with `virtual: true` is not on the wire and not in the JSON value; it only holds
the calculated value, so that later fields and weights can use it instead of repeating the expression. It needs a type
(the type of the value) and is always calculated, also when decoding:

```yaml
struct: TextureRun
weight: count
fields:
  - {name: control, type: TextureRunControl}
  - {name: high, type: varuint32, if: control.extended}
  - {name: count, type: u32, computed: "control.extended ? (high << 6) | control.low : control.low", virtual: true}
  - {name: values, type: {array: u16, length: count}, if: control.data}
```

**Reading and writing.** Bits are read most significant bit first from the current byte. When the value ends, the
padding fills the byte up with the leading bits of `fill` (`0xb4` is `10110100`: one bit of padding is `1`, three bits are
`101`); with `always: true` a value that already ends on a boundary is followed by a whole `fill` byte. Decoding checks
the padding against that pattern (`check`): `strict` makes another pattern an error ("Invalid padding at bit N: ..."), `warn` a
warning, `ignore` accepts it; a missing padding byte is an error in all three. Padding is not part of the value, so
bytes with other padding decode, and encode again to the pattern. Details:

- `{uint: n}` reads `n` bits (`n` = 0 reads nothing); a value that doesn't fit the width, or the range of `excess` or `int`, is an
  encode error ("8 doesn't fit uint 3 (0..7)"). A width that is not in 0 to 64 (from an expression) is an error when reading
  and writing.
- `{bitvar: g}` writes the lowest `g` bits of the value, with a continue bit in front of them, until the rest is 0; the value 0
  is one group. Reading accepts a group of zeros at the end ("useless" groups) with a warning (the bytes encode to the
  minimal form, so the round trip changes them); a value with more than `max` bits, or one that doesn't stop after the groups
  `max` allows, is an error ("VarInt is too long").
- A bit tag is read as `{uint: n}`; a tag that no case has is an error when decoding (the validator reports unused tags
  as information).
- With `total`, decoding reads elements until the weights add up: an element that goes past the total is an error ("Element
  [i] adds W to R, which is past the total T"), and so is one that weighs 0 without reading any bits. Encoding checks the same
  and that the weights add up to the total, so a value with too few or too many elements, or one after the total, is rejected.
- A virtual field is calculated whenever a later field or a weight reads it, also when decoding.
- Test cases and the Simulate page work on any type that has a region (`RleRegion`) but not on one made of bits itself
  (`RleNode`): those only exist inside a region, so the validator rejects them as a test's `type`, and fuzzing and the
  generated code's checks leave them out. Fuzz a struct that holds a region instead. For a region that is a total list, a
  random value is made element by element and drawn again until the weight fits the rest of the total; when no element does
  the seed is skipped, not counted as a failure.
- The span tree (Simulate page, `decode --tree`) has bit positions for the nodes in a region: `BitOffset` and `BitLength`
  (shown as `byte.bit+Nb` in the web UI), while `Offset` and `Length` stay the bytes they cover, partial ones included.
  The region has a `content` node and a `padding` node. A test case that differs in bytes names the field of the first
  bit that differs.

**Mixing.** A struct or variant is either made of bits or of bytes: a field that is a bit type next to a byte field is an
error, and so is a bit definition that is used in a byte context too (it then has nothing on the wire of its own in one of
them). Regions don't nest, and `u8` and the other byte types are not bit types.

The key `bits` of a *bit field member* (`{name: x, bits: 5}`) is unrelated: bit fields pack members into one integer
of the byte stream, a bit region reads a stream of bits.

### Struct parameters

A struct can take values from the struct that uses it, for what depends on data outside it: a version, a size, a flag
read earlier.

```yaml
struct: Section
params: {size: u8, wide: bool, mode: Mode}   # a bool, an integer or an enum each
fields:
  - {name: items, type: "u8[size]"}
  - {name: extra, type: u16, if: wide}
  - {name: tail, type: u8, if: "mode == Mode::on"}
```

```yaml
struct: Chunk
fields:
  - size: u8
  - wide: bool
  - first: "Section(size, wide, Mode::on)"                  # short form: Name(arguments)
  - {name: second, type: {type: Section, args: ["size & 7", "false", "Mode::off"]}}   # mapping form: args are expressions
  - rest: "Section(2, true, Mode::off)[3]"
```

Parameters are not on the wire. Inside the struct they are names like fields (in `if`, `computed`, lengths, tags and
arguments for other structs), and a field can't have a parameter's name. The arguments are
[expressions](#expressions) over the earlier fields and parameters of the struct that holds the reference, one per
parameter in order; an integer argument has to fit the parameter's type. They are evaluated for each reference, so
`Section(...)[3]` gives all three the same ones.

Parameters can't go further than that:

- Packets don't have parameters, and a struct with parameters can only be used in a struct's field (also inside an array,
  optional, map or `sized`), not as a variant case, an alias target or a type argument of a native type.
- The simulator needs the arguments to decode or encode one: `decode 'Section(1, false, Mode::off)'` takes constants. Fuzzing
  and `identify` leave such structs out.
- Generated code reads and writes them with the values as extra arguments (`Section.Read(reader, size, wide, mode)`),
  and they don't implement `FormatSerializable`. The `netty` generator has no `CODEC` for them; the structs holding
  them get `NettyFormat.codec` ones. Other code generators (plugins) report them as unsupported until they implement it.

### Native types

A native type is one the DSL can't describe; code that comes with Format Studio reads, writes, shows and generates
it. It is written as its name with arguments, `name(a, b)`, or as `{native: name, args: [a, b]}` (needed when an
argument contains `,` outside brackets, `{` or `:`). Some take a type as an argument, e.g. `zlib(Chunk[u8])`; such an
argument can also be a type mapping in the long form (`args: [{type: Shade, as: u16}]`). Arguments left out, or written as `default`, come from the project's
`defaults` under the type's name (one value, or a list), then from the parameter's own default; a required one that
is still missing is an error. The name of a native type always means the native type: a definition can't use it.

| Native type | Parameters | Value |
|---|---|---|
| `nbt` | `flavor`: `java` (big endian, named root), `java-network` (unnamed root, since 1.20.2), `bedrock` (little endian), `bedrock-network` (varints); no default | SNBT text, or `{"name": ..., "snbt": ...}` for a named root |

`nbt` is a native type of the [`minecraft` library](libraries.md#the-minecraft-library): a project declares
`dependencies: [minecraft]` to use it. Generated code reads and writes NBT as its raw bytes, with code from the library
that is written into the output (`Natives/` or the `natives` package). Projects and libraries can declare native types of their own,
implemented in .NET plugins: see [native types of your own](natives.md).

### Expressions

Used by `if`, `computed`, lengths and external tags: integer and float arithmetic, `== != < <= > >=`, `&& || !`,
`& | ^ ~ << >>`, `c ? a : b`, `a.b` (fields of a struct value), `a[i]`, `Enum::member`, `_parent`, `_root`, and the
functions `len(x)`, `bytelen(x)` (UTF-8 byte count), `tagof(variant)`, `min(a, b, ...)`, `max(a, b, ...)`, `bitlen(x)`,
`sizeof(a, b, ...)` and `crc32(a, b, ...)` ([sizes and checksums](#sizes-and-checksums)).
Conditions and lengths can only use earlier fields (and [parameters](#struct-parameters)); computed fields can use any field.

- `min` and `max` take two or more numbers. The result is an integer if all arguments are integers, otherwise a float.
- `bitlen(x)` is the number of bits of an integer `x >= 0`: `bitlen(0)` is 0, `bitlen(1)` is 1, `bitlen(255)` is 8,
  `bitlen(256)` is 9. `bitlen(n - 1)` is the bit width of an index into `n` values (`ceil(log2(n))`: 0 for 1 value, 1 for 2,
  2 for 3 or 4, 3 for 5 to 8). The simulator reports a negative or non-integer argument as an error; generated code
  doesn't check, and gives 64 for a negative value.
- `len`, `bytelen`, `tagof` and `bitlen` take exactly one argument. The validator reports unknown function names and wrong
  argument counts. `sizeof` and `crc32` take one or more field names.
- The C generator doesn't support `min`, `max`, `bitlen`, `sizeof`, `crc32` and `verify: strict` yet; the definitions that use them are reported as errors.

#### Sizes and checksums

```yaml
struct: Image
fields:
  - {name: blocks, type: i32, computed: "(sizeof(blocks, body) + 511) / 512", verify: strict}
  - {name: body, type: bytes}
  - {name: crc, type: u32, computed: "crc32(body)", verify: strict}
```

- `sizeof(f1, f2, ...)` is the number of bytes the listed fields are encoded as, together. `crc32(f1, f2, ...)` is the standard
  CRC-32 (IEEE 802.3, reflected, polynomial 0xEDB88320, initial value and final xor 0xFFFFFFFF; the checksum of the bytes
  of `123456789` is 0xCBF43926) of those bytes, one field after the other in the listed order. The result is between 0 and
  4294967295, so a field that is only the checksum (`computed: "crc32(data)"`) must be a `u32` or a wider integer; the validator
  reports `i32`, `varint32` and the narrower types.
- The arguments are names of fields of the same struct. They are not evaluated, and not parameters, paths (`a.b`), align fields or
  other expressions. The functions can only be used in the expression of a computed field, not in `if`, lengths or tags, and can
  be part of arithmetic (`(sizeof(a, b) + 511) / 512`).
- A field is encoded as the struct writes it: a `const` field with its constant, a computed field with its calculated value (the
  fields it uses are calculated first), the other fields with their values. A field whose `if` is false has no bytes and adds 0.
- The field that is being calculated has no bytes yet. `sizeof` counts it with its fixed size, so the first example's `blocks`
  includes its own four bytes. That needs a type of fixed size (fixed-width integers, floats, enums, bit fields, structs and
  fixed-length bytes and arrays of those); for a variable-length integer, a string or a list the validator reports a cycle. `crc32`
  can't include the field it is calculated for. A computed field named in the arguments has to come before the field that uses it
  (later ones are not calculated yet); the validator reports it.
- `verify: warn` or `verify: strict` (only with `computed`) checks when decoding that the value read is what the expression
  gives, calculated from the other values read. A mismatch is a warning for `warn`, and an error for `strict`. The simulator
  encodes the values read again to find sizes and checksums, so it only verifies data that encodes back to the same bytes
  (canonical data); a checksum over data that a writer wouldn't have produced in this form fails `strict`. Computed fields the
  expression uses are taken as read, not calculated again. Generated code checks `verify: strict` and throws the runtime's data
  exception; `verify: warn` does nothing there (the generated runtimes have no warnings). Without `verify` nothing is checked.
- A checksum of bytes that are somewhere else than in the fields of the struct (e.g. over the data of another record) can't be
  expressed; keep such a field a plain field.

### JSON values

The simulator represents values as JSON: numbers, `true`/`false`, strings, UUIDs as strings, bytes as hex strings,
enum members by name (or a number for unknown values; flags as `"a | b"`), structs and bit fields as objects,
variants as `{"caseName": value}` (or `"caseName"` for cases without data), absent optional/conditional values as
`null` or a missing key, maps as an object (string keys) or a list of `{key, value}`, NBT as SNBT text or
`{"name": ..., "snbt": ...}` when the root tag has a name.
