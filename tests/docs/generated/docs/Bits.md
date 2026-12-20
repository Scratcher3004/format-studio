<!-- format-studio:generated from docs/Bits.fsdoc.md. Edit that file, not this one. -->

# Bit streams

## LightNode<a id="fs-LightNode"></a>

One node of a light stream.

Variant made of bits, most significant bit first. Tag: `uint(2)` (2 bits). Size: 6 or more bits. The sizes of the cases do not include the tag.

| Tag | Case | Type | Bits | Weight | Notes |
|---|---|---|---:|---|---|
| `0b00` | `arbitrary` | [`LightArbitrary`](#fs-LightArbitrary) | 4+ | `count` |  |
| `0b01` | `repeat` | [`LightRun`](#fs-LightRun) | 8..48 | `count` |  |
| `0b10` | `increasing` | [`LightRun`](#fs-LightRun) | 8..48 | `count` |  |
| `0b11` | `decreasing` | [`LightRun`](#fs-LightRun) | 8..48 | `count` |  |

### Case `arbitrary` (tag 0b00)

Bit offsets are counted from the start of the case.

| Bit | Bits | Name | Type | Notes |
|---:|---:|---|---|---|
| 0 | 2 | (tag) | `uint(2)` | Always `0b00`. |
| 2 | 4..44 | `count` | `bitvar(3)` | At least 1. |
| - | `count * 4` | `nibbles` | `uint(4)[count]` |  |

### Case `repeat` (tag 0b01)

Bit offsets are counted from the start of the case.

| Bit | Bits | Name | Type | Notes |
|---:|---:|---|---|---|
| 0 | 2 | (tag) | `uint(2)` | Always `0b01`. |
| 2 | 4 | `value` | `uint(4)` |  |
| 6 | 4..44 | `count` | `bitvar(3)` | At least 1. |

### Case `increasing` (tag 0b10)

Same as case `repeat`.

### Case `decreasing` (tag 0b11)

Same as case `repeat`.

## HeightmapNode<a id="fs-HeightmapNode"></a>

marker 00 repeat, 01 steps, 10 small variations, 11 raw.

Made of bits, most significant bit first. Size: 2 or more bits. Bit offsets are counted from the start of the structure.

Parameters: `maxBits` (`u8`).

Weight in a list with a total: `marker == 0 ? count : (marker == 1 ? stepCount + 1 : (marker == 2 ? n + 1 : n))`.

| Bit | Bits | Name | Type | Notes |
|---:|---:|---|---|---|
| 0 | 2 | `marker` | `uint(2)` |  |
| 2 | 4..44 | `count` | `bitvar(3)` | Only present if `marker == 0`. At least 1. |
| - | `maxBits` | `value` | `uint(maxBits)` | Only present if `marker == 0`. |
| - | `maxBits` | `base` | `uint(maxBits)` | Only present if `marker == 1 \|\| marker == 2`. |
| - | 4..44 | `stepCount` | `bitvar(3)` | Only present if `marker == 1`. At least 2. |
| - | 3 | `step` | `uint(3, excess 4)` | Offset-binary, 000 = -4, 100 = 0, 111 = +3. Only present if `marker == 1`. |
| - | 4..44 | `n` | `bitvar(3)` | Only present if `marker >= 2`. At least 1. |
| - | `n * 3` | `deltas` | `uint(3, excess 4)[n]` | Only present if `marker == 2`. |
| - | `n * maxBits` | `values` | `uint(maxBits)[n]` | Only present if `marker == 3`. |

## LightArbitrary<a id="fs-LightArbitrary"></a>

Made of bits, most significant bit first. Size: 4 or more bits.

| Bits | Name | Type | Notes |
|---:|---|---|---|
| 4..44 | `count` | `bitvar(3)` | At least 1. |
| `count * 4` | `nibbles` | `uint(4)[count]` |  |

## LightRun<a id="fs-LightRun"></a>

Value or start first, then count (unlike RLE).

Made of bits, most significant bit first. Size: 8 to 48 bits. Bit offsets are counted from the start of the structure.

| Bit | Bits | Name | Type | Notes |
|---:|---:|---|---|---|
| 0 | 4 | `value` | `uint(4)` |  |
| 4 | 4..44 | `count` | `bitvar(3)` | At least 1. |

## RleNode<a id="fs-RleNode"></a>

One node of a paletted RLE stream. marker 00 arbitrary, 01 repeat, 10 single, 11 double. Weights are count, count, 1, 2.

Made of bits, most significant bit first. Size: 2 or more bits. Bit offsets are counted from the start of the structure.

Parameters: `width` (`u8`).

Weight in a list with a total: `marker < 2 ? count : (marker == 2 ? 1 : 2)`.

| Bit | Bits | Name | Type | Notes |
|---:|---:|---|---|---|
| 0 | 2 | `marker` | `uint(2)` |  |
| 2 | 4..44 | `count` | `bitvar(3)` | Only present if `marker < 2`. At least 1. |
| - | `count * width` | `indices` | `uint(width)[count]` | Only present if `marker == 0`. |
| - | `width` | `index` | `uint(width)` | Only present if `marker != 0`. |

## RleRuns<a id="fs-RleRuns"></a>

Bit-domain list of nodes that cover the cells. Used inside bit regions.

Made of bits, most significant bit first. Size: 0 or more bits.

Parameters: `cells` (`u32`), `width` (`u8`).

| Bits | Name | Type | Notes |
|---:|---|---|---|
| 0+ | `nodes` | [`RleNode`](#fs-RleNode)`(width)[total cells]` | Elements follow until their weights add up to `cells`. |

## Index of all variants

- [`JournalBody`](Overview.md#fs-JournalBody) - The part of an entry after the kind.
- [`LightNode`](#fs-LightNode) - One node of a light stream.
