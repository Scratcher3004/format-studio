<!-- format-studio:generated from docs/Reference.fsdoc.md. Edit that file, not this one. -->

# Reference

Everything that no other document has. In a template, [[size:Name]] is the size of a definition.

- [`LightData`](#fs-LightData) - 4096 nibbles in node form.
- [`ChunkData`](#fs-ChunkData) - The data of a chunk (the blob without its envelope), trimmed for the fixture.
- [`Rotation`](#fs-Rotation) - Quarter turns.
- [`SectionFlagData`](#fs-SectionFlagData) - One big endian long at the end of a section: the number of non-air blocks, and how many light values are 0 or 15.
- [`Sides`](#fs-Sides) - Which sides of a block are open, and how it is rotated.
- [`FixedString7`](#fs-FixedString7) - 8 bytes.
- [`SectionTable`](#fs-SectionTable) - The chunk table of a section file: 1024 entries indexed by x + z * 32.
- [`Utf`](#fs-Utf) - Minecraft's readUtf and writeUtf, a string with a VarInt byte length.
- [`SectionFeatures`](#fs-SectionFeatures) - The feature flags of a section file, one big endian int.
- [`Section`](#fs-Section) - A trimmed section: a palette and a paletted RLE stream after the number of bytes it takes up.
- [`SetBlock`](#fs-SetBlock) - Changes one block.
- [`MainTable`](#fs-MainTable) - One table of the main file's chain.
- [`MainTableEntry`](#fs-MainTableEntry) - 16 bytes.

## Packets

### SetBlock<a id="fs-SetBlock"></a>

Changes one block.

Packet id `0x27` (groups `play`, `clientbound`; protocol `play_clientbound`). Size: 27 to 31 bytes. Byte order: big endian. Offsets are counted from the start of the packet data.

Protocol `play_clientbound`: Packets the server sends while the game is running.

| Offset | Size | Name | Type | Notes |
|---:|---:|---|---|---|
| 0 | 4 | `x` | `i32` |  |
| 4 | 2 | `y` | `i16` |  |
| 6 | 4 | `z` | `i32` |  |
| 10 | 1..5 | `state` | `varint32` | The block state id. |
| - | 16 | `name` | `string(ascii, 16, pad zero)` | A short label. Padded with zero bytes up to the length. |

## Structs

### ChunkData<a id="fs-ChunkData"></a>

The data of a chunk (the blob without its envelope), trimmed for the fixture.

Size: 10 or more bytes. Byte order: big endian.

Parameters: `version` (`varint32`), `compressed` (`bool`).

| Size | Name | Type | Notes |
|---:|---|---|---|
| 1..5 | `dataFixVersion` | `varint32` | The Minecraft data version of the data. |
| 1+ | `biomes` | [`Utf`](#fs-Utf)`[varint32]` | The global biome palette (plain strings, not ring buffer strings). |
| 8 | `flags` | [`SectionFlagData`](#fs-SectionFlagData) |  |
| 1+ | `custom` | `u8[varint32]` | Custom data, since version 2. Only present if `version >= 2`. |

### MainTable<a id="fs-MainTable"></a>

One table of the main file's chain. length counts the whole table including its 16 byte header. The bytes after count entries can hold stale entries: they are ignored when reading, and written as zeros.

Size: 16 or more bytes. Byte order: big endian. Offsets are counted from the start of the structure.

| Offset | Size | Name | Type | Notes |
|---:|---:|---|---|---|
| 0 | 4 | `length` | `i32` | Bytes of the whole table, including this header. At least 16. |
| 4 | 8 | `continuation` | `i64` | Byte offset of the next table; -1 for none; otherwise a multiple of 512. |
| 12 | 4 | `count` | `i32` | The entries in use. Computed: `len(entries)`. At least 0. |
| 16 | `length - 16` | `entries` | `sized(`[`MainTableEntry`](#fs-MainTableEntry)`[count], length - 16)` | The rest of the region is filled with zero bytes. Other bytes are ignored. |

### MainTableEntry<a id="fs-MainTableEntry"></a>

16 bytes. The location is patched in place (bytes 8 to 15).

Size: 16 bytes. Byte order: big endian. Offsets are counted from the start of the structure.

| Offset | Size | Name | Type | Notes |
|---:|---:|---|---|---|
| 0 | 4 | `chunkX` | `i32` |  |
| 4 | 4 | `chunkZ` | `i32` |  |
| 8 | 8 | `location` | [`ChunkLocation`](Overview.md#fs-ChunkLocation) |  |

### Section<a id="fs-Section"></a>

A trimmed section: a palette and a paletted RLE stream after the number of bytes it takes up.

Size: 2 or more bytes.

Parameters: `cells` (`u32`), `compressed` (`bool`).

| Size | Name | Type | Notes |
|---:|---|---|---|
| 1..5 | `localPaletteSize` | `varint32` | The number of block states of the section. At least 1. |
| 0+ | `localPalette` | `varint32[localPaletteSize]` | Indices in the chunk's block palette. |
| 1+ | `blockData` | `sized(bits(`[`RleRuns`](Bits.md#fs-RleRuns)`(cells, ...)), varint32)` | The index has the number of bits that the palette size needs (see compressed). Only present if `localPaletteSize != 1`. Bit stream, most significant bit first. The last byte is padded with the leading bits of `0xb4`. A stream that ends on a byte boundary is followed by a whole padding byte. Other padding is an error. |
| 1 | `lightFlags` | `u8` | Bits 0 and 1: block light all 0 or all 15. At most 15. |
| 1+ | `blockLight` | [`LightData`](#fs-LightData) | Only present if `(lightFlags & 3) == 0`. |

## Enums

### Rotation<a id="fs-Rotation"></a>

Quarter turns.

Enum on `u8` (1 byte). Other values are not allowed.

| Value | Name | Notes |
|---:|---|---|
| 0 | `none` |  |
| 1 | `quarter` |  |
| 2 | `half` |  |
| 3 | `three` |  |

## Bit fields

### SectionFeatures<a id="fs-SectionFeatures"></a>

The feature flags of a section file, one big endian int.

Bit field on `u32` (4 bytes, big endian). The first member is in the least significant bits.

| Bits | Width | Name | Type | Notes |
|---:|---:|---|---|---|
| 31..1 | 31 | `reserved` | `unsigned` |  |
| 0 | 1 | `swapTable` | `bool` | The file has swap tables. |

### SectionFlagData<a id="fs-SectionFlagData"></a>

One big endian long at the end of a section: the number of non-air blocks, and how many light values are 0 or 15.

Bit field on `u64` (8 bytes, big endian). The first member is in the least significant bits.

| Bits | Width | Name | Type | Notes |
|---:|---:|---|---|---|
| 63..61 | 3 | `unused` | `unsigned` |  |
| 60..49 | 12 | `blockLight15` | `unsigned` |  |
| 48..37 | 12 | `blockLight0` | `unsigned` |  |
| 36..25 | 12 | `skyLight15` | `unsigned` |  |
| 24..13 | 12 | `skyLight0` | `unsigned` |  |
| 12..0 | 13 | `nonAir` | `unsigned` |  |

### Sides<a id="fs-Sides"></a>

Which sides of a block are open, and how it is rotated.

Bit field on `u16` (2 bytes, big endian). The first member is in the most significant bits.

| Bits | Width | Name | Type | Notes |
|---:|---:|---|---|---|
| 15 | 1 | `open` | `bool` |  |
| 14..12 | 3 | `rotation` | [`Rotation`](#fs-Rotation) | Quarter turns. |
| 11..7 | 5 | `offset` | `signed` |  |
| 6..0 | 7 | (unused) |  |  |

## Aliases

### FixedString7<a id="fs-FixedString7"></a>

8 bytes. A length byte (0 to 7), that many ASCII characters, then zero padding. The padding is not checked when reading.

Alias of `sized(string(ascii, u8, max 7), 8)`. Size: 8 bytes. The rest of the region is filled with zero bytes. Other bytes are ignored.

Offsets are counted from the start of the value.

| Offset | Size | Name | Type | Notes |
|---:|---:|---|---|---|
| 0 | 1 | (length) | `u8` | Number of bytes of the string. At most 7. |
| 1 | 0..7 | (characters) | `string(ascii)` | The characters of the string, in ASCII. At most 7 characters. |
| - | 0..7 | (fill) | `bytes` | The rest of the region is filled with zero bytes. Other bytes are ignored. |

### LightData<a id="fs-LightData"></a>

4096 nibbles in node form. Nibble order is stream order (2 per byte, high nibble first).

Alias of `bits(`[`LightNode`](Bits.md#fs-LightNode)`[total 4096])`. Size: 1 or more bytes. Bit stream, most significant bit first. The last byte is padded with the leading bits of `0xb4`. A stream that ends on a byte boundary is followed by a whole padding byte. Other padding is an error. Elements follow until their weights add up to `4096`.

### SectionTable<a id="fs-SectionTable"></a>

The chunk table of a section file: 1024 entries indexed by x + z * 32. Block 0 means no chunk.

Alias of [`ChunkLocation`](Overview.md#fs-ChunkLocation)`[1024]`. Size: 8192 bytes. Byte order: big endian.

### Utf<a id="fs-Utf"></a>

Minecraft's readUtf and writeUtf, a string with a VarInt byte length.

Alias of `string(utf8, varint32, max 32767)`. Size: 1 to 98304 bytes.

| Size | Name | Type | Notes |
|---:|---|---|---|
| 1..3 | (length) | `varint32` | Number of bytes of the string. At most 98301. |
| 0..98301 | (characters) | `string(utf8)` | The characters of the string, in UTF-8. At most 32767 characters. |
