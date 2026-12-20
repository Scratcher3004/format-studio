<!-- format-studio:generated from docs/Overview.fsdoc.md. Edit that file, not this one. -->

# Overview of the fixture format

This text is written by hand. The tables below are generated from the definitions.

Numbers are big endian unless a type says otherwise. Strings, bytes, arrays and maps that do not state a length start with their length, written as `varint32`, unless a type names its prefix. Strings are UTF-8 unless a type names an encoding. Padding that differs from what a writer writes is a warning unless a field names its check.

The main header is 32 bytes long and starts with the magic number 0x4d434353.
The address of the journal is at offset 26 of the header.

## Header

<a id="fs-MainHeader"></a>Size: 32 bytes. Byte order: big endian. Offsets are counted from the start of the structure.

| Offset | Size | Name | Type | Notes |
|---:|---:|---|---|---|
| 0 | 4 | `magic` | `i32` | MCCS as ASCII. Always `0x4d434353`. |
| 4 | 4 | `headerVersion` | `i32` | The version the file was last saved in. Range: 1 to 3. |
| 8 | 4 | `oldestVersion` | `i32` | The oldest data version that might still be present in any part of any file. At least 1. |
| 12 | 8 | `mcVersion` | [`FixedString7`](Reference.md#fs-FixedString7) |  |
| 20 | 1 | `multiFile` | `u8` | Whether some chunks were stored in section files. |
| 21 | 5 | `nbtAddress` | [`BlockAddress`](#fs-BlockAddress) | The world NBT block; 0 for none. Patched in place at file offset 21. |
| 26 | 5 | `journalBlock` | [`BlockAddress`](#fs-BlockAddress) | The main journal, 8 in new files; 0 for none. Patched at file offset 26. |
| 31 | 1 | `reserved` | `u8` |  |

<a id="fs-BlockAddress"></a>Alias of `u40`. Size: 5 bytes. Byte order: big endian.

### Chunks

A chunk is stored as a blob, padded to whole blocks. Text in a partial is copied like any other.

<a id="fs-ChunkBlob"></a>Size: 512 or more bytes. Byte order: big endian. Offsets are counted from the start of the structure.

| Offset | Size | Name | Type | Notes |
|---:|---:|---|---|---|
| 0 | 1..5 | `version` | `varint32` | Range: 1 to 3. |
| after `version` | 1..98304 | `minecraftVersion` | [`Utf`](Reference.md#fs-Utf) |  |
| after `minecraftVersion` | 1 | `compression` | `u8` | 0 none, 1 Zstd, 2 Snappy, 3 ZLib. Only 0 can be read. At most 3. |
| after `minecraftVersion` + 1 | 4 | `compressedLength` | `i32` | Only present if `compression != 0`. |
| - | 4 | `uncompressedLength` | `i32` | Only present if `compression != 0`. |
| - | 10+ | `data` | [`ChunkData`](Reference.md#fs-ChunkData)`(version, false)` | Only present if `compression == 0`. |
| - | `compressedLength` | `compressedData` | `bytes[compressedLength]` | Only present if `compression != 0`. |
| - | 0..511 | `padding` | `align(512)` | Padding up to a multiple of 512 bytes, counted from the start of `ChunkBlob`. The padding is zero bytes. Other bytes are ignored. |

```
<!-- fs:layout NotADirective -->
```

#### Tiles

<a id="fs-TileXz"></a>Bit field on `u8` (0x1 byte). The first member is in the most significant bits.

| Bits | Width | Name | Type | Notes |
|---:|---:|---|---|---|
| 7..4 | 4 | `z` | `unsigned` |  |
| 3..0 | 4 | `x` | `unsigned` |  |

<a id="fs-ChunkLocation"></a>Bit field on `u64` (0x8 bytes, big endian). The first member is in the most significant bits.

| Bits | Width | Name | Type | Notes |
|---:|---:|---|---|---|
| 63..24 | 40 | `block` | `unsigned` | Block address of the chunk data. 0 means no chunk. |
| 23..0 | 24 | `sizeMinus1` | `unsigned` | Size in 512 byte blocks, minus 1. |

## Section header

### SectionHeader<a id="fs-SectionHeader"></a>

The first block (512 bytes) of a section file. The chunk table follows at byte 512.

Size: 512 bytes. Byte order: big endian. Offsets are counted from the start of the structure.

| Offset | Size | Name | Type | Notes |
|---:|---:|---|---|---|
| 0 | 4 | `magic` | `i32` | Always `0x4d434353`. |
| 4 | 4 | `headerVersion` | `i32` | Range: 1 to 3. |
| 8 | 4 | `oldestVersion` | `i32` | At least 1. |
| 12 | 8 | `mcVersion` | [`FixedString7`](Reference.md#fs-FixedString7) | Read, but not used by the loader. |
| 20 | 12 | `reserved` | `bytes[12]` | Offsets 20 to 31. |
| 32 | 5 | `journalBlock` | [`BlockAddress`](#fs-BlockAddress) | Offset 32. Only read from version 3 on. |
| 37 | 5 | `swapTableBlock` | [`BlockAddress`](#fs-BlockAddress) | Offset 37. 0 without swap tables. |
| 42 | 5 | `swapStateBlock` | [`BlockAddress`](#fs-BlockAddress) | Offset 42. 0 without swap tables. |
| 47 | 4 | `features` | [`SectionFeatures`](Reference.md#fs-SectionFeatures) | Offset 47. |
| 51 | 461 | `padding` | `align(512)` | Reserved bytes up to the end of the block; not read. Padding up to a multiple of 512 bytes, counted from the start of `SectionHeader`. The padding is zero bytes. Other bytes are ignored. At most 512 bytes before the padding. |

## Journal

### Structs

#### Journal<a id="fs-Journal"></a>

One journal entry, in the journal region of 8 blocks (4096 bytes), zero padded.

Size: 4096 bytes. Byte order: big endian. Offsets are counted from the start of the structure.

| Offset | Size | Name | Type | Notes |
|---:|---:|---|---|---|
| 0 | 4 | `magic` | `i32` | MCCJ as ASCII. Always `0x4d43434a`. |
| 4 | 4 | `phase` | [`JournalPhase`](#fs-JournalPhase) |  |
| 8 | 4 | `kind` | `i32` | 0 none (cleared), 1 chunk, 2 world NBT, 3 chunk batch. Computed: `tagof(body)`. Range: 0 to 3. |
| 12 | 8+ | `body` | [`JournalBody`](#fs-JournalBody) | The case is chosen by `kind`. |
| - | 0..4095 | `padding` | `align(4096)` | Padding up to a multiple of 4096 bytes, counted from the start of `Journal`. The padding is zero bytes. Other bytes are ignored. At most 4096 bytes before the padding. |

#### JournalBatch<a id="fs-JournalBatch"></a>

The body of a batch entry. The CRC covers exactly the 36 * count bytes of the records after it, not the header.

Size: 8 or more bytes. Byte order: big endian. Offsets are counted from the start of the structure.

| Offset | Size | Name | Type | Notes |
|---:|---:|---|---|---|
| 0 | 4 | `count` | `i32` | Computed: `len(records)`. Range: 1 to 113. |
| 4 | 4 | `crc` | `u32` | The Kotlin code keeps it as a signed int, with the same four bytes. Computed: `crc32(records)`. Checked when reading: a mismatch is an error. |
| 8 | `count * 36` | `records` | [`JournalRecord`](#fs-JournalRecord)`[count]` |  |

#### JournalRecord<a id="fs-JournalRecord"></a>

36 bytes. The body of a single entry, and one element of a batch. Locations and sizes are in 512 byte blocks.

Size: 36 bytes. Byte order: big endian. Offsets are counted from the start of the structure.

| Offset | Size | Name | Type | Notes |
|---:|---:|---|---|---|
| 0 | 4 | `x` | `i32` | Chunk X. |
| 4 | 4 | `z` | `i32` | Chunk Z. |
| 8 | 8 | `oldLocation` | `i64` | Old block address; 0 is none. |
| 16 | 4 | `oldSize` | `i32` |  |
| 20 | 8 | `newLocation` | `i64` | New block address; 0 is none. |
| 28 | 4 | `newSize` | `i32` |  |
| 32 | 4 | `crc` | `i32` | CRC32 of the new data. 0 skips the check. |

### Variants

#### JournalBody<a id="fs-JournalBody"></a>

The part of an entry after the kind. Kind 0 is a cleared journal (the record is all zeros). Kind 3 is understood only by section files.

Variant. The tag is not stored in the variant: the field that uses it gives it. Size: 8 or more bytes.

Used by `Journal.body` (tag: `kind`).

| Tag | Case | Type | Size | Notes |
|---|---|---|---:|---|
| `0` | `none` | [`JournalRecord`](#fs-JournalRecord) | 36 |  |
| `1` | `chunk` | [`JournalRecord`](#fs-JournalRecord) | 36 |  |
| `2` | `nbt` | [`JournalRecord`](#fs-JournalRecord) | 36 | The world NBT. |
| `3` | `chunkBatch` | [`JournalBatch`](#fs-JournalBatch) | 8+ |  |

### Enums

#### JournalPhase<a id="fs-JournalPhase"></a>

Enum on `i32` (4 bytes, big endian). Values that are not listed are kept.

| Value | Name | Notes |
|---:|---|---|
| 0 | `clear` |  |
| 1 | `prepared` |  |

## Contents of this document

- [`BlockAddress`](#fs-BlockAddress) - A 40 bit block number (512 byte blocks), written as one byte (the most significant), then four bytes.
- [`ChunkBlob`](#fs-ChunkBlob) - A chunk as it is stored in the section files: its version, the Minecraft version it was saved with, the compression and the data, zero padded to whole blocks of 512 bytes (the padding is not checked).
- [`ChunkLocation`](#fs-ChunkLocation) - 8 bytes, one big endian u64.
- [`Journal`](#fs-Journal) - One journal entry, in the journal region of 8 blocks (4096 bytes), zero padded.
- [`JournalBatch`](#fs-JournalBatch) - The body of a batch entry.
- [`JournalBody`](#fs-JournalBody) - The part of an entry after the kind.
- [`JournalPhase`](#fs-JournalPhase)
- [`JournalRecord`](#fs-JournalRecord) - 36 bytes.
- [`MainHeader`](#fs-MainHeader) - The first 32 bytes of world.mccs.
- [`SectionHeader`](#fs-SectionHeader) - The first block (512 bytes) of a section file.
- [`TileXz`](#fs-TileXz) - The position of a tile entity in its chunk section, 4 bits each.
