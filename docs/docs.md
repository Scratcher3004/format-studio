# Documentation: layout tables and documents

Format Studio writes the reference of a format for you. For every definition it makes a layout table: the fields in
wire order with offset, size, type and notes. You put these tables into markdown documents of your own, between the
text you write by hand. The tables are always made from the definitions, so they cannot drift from the format. The text
is yours: no tool writes it.

The documentation is made by the `markdown` generator. It is an ordinary [codegen target](codegen.md), so `generate`,
`generate --check` and the web UI's *Code generation* page work with it, and so does CI.

```yaml
codegen:
  - name: docs
    generator: markdown
    output: generated/docs     # inside the project folder
```

## Quick start

Add the target above and run `format-studio docs`. Without templates this writes one document, `Reference.md`, with
every definition of the project in a section, grouped by kind. It is a start, and often enough for a first look:

```
format-studio docs --project my-format
format-studio show MainHeader --target markdown     # the entry of one definition, no target needed
```

To write the documents yourself, add templates. A template is a markdown file in `docs/` whose name ends with
`.fsdoc.md`. Most of it is your text. A line that is one comment of the form `<!-- fs:NAME ... -->` is a directive and is
replaced by generated text:

```markdown
# The file format

A file starts with a header of [[size:MainHeader]] bytes.

<!-- fs:layout MainHeader -->

## Everything else

<!-- fs:remaining group=kind level=4 -->
```

`docs/Overview.fsdoc.md` makes `generated/docs/Overview.md`. The directives are comments, so a renderer that shows the
template as it is hides them.

| Command | |
|---|---|
| `format-studio docs [<target>...]` | Writes the documents of the markdown targets |
| `format-studio docs --check` | Writes nothing; exit code 1 when a document is not up to date (use it in CI; `generate --check` does the same) |
| `format-studio docs --dry-run`, `--no-clean` | As for `generate`: count only; keep stale files |
| `format-studio docs list [<target>...]` | The documents, the definitions in each and those that are in none |
| `format-studio docs verify [<type>...] [--iterations N] [--seed S]` | Checks the offsets and sizes of the tables against the simulator, [below](#checking-the-tables) |
| `format-studio show <type> --target markdown` | The entry of one definition |

The `docs` command is `generate` for the targets of the markdown generator. Without such a target it exits with
code 2 and prints the target to add.

## The layout table

Each kind of definition has a table that fits it. A definition's `title` and `doc` ([definitions](dsl.md#definitions))
are its description; `doc` is markdown, and a `title` stands in for a missing `doc` (with `names=title` the title is the
name instead and is not said twice). A field's `doc` or `title` goes into the Notes column.

| Kind | Columns |
|---|---|
| struct, packet | Offset, Size, Name, Type, Notes |
| bit struct | Bit, Bits, Name, Type, Notes (a struct made of [bit types](dsl.md#bit-regions)) |
| enum | Value, Name, Notes |
| bit field | Bits, Width, Name, Type, Notes |
| variant | Tag, Case, Type, Size, Notes (and Weight when a case has one) |
| alias | A paragraph: what it is an alias of, its size. Strings and similar aliases get rows. |

Above each table is one line of facts: the size, the byte order and, for a packet, its id, groups and protocol. A
table is a plain pipe table without padding, so a change of one cell is a change of one line in a diff. The `doc` of the
protocols of a packet follows the facts as a paragraph of its own. For a variant that stores its tag, the sizes of its cases
leave the tag out, and the line says so.

An example, from the MCCS world format:

```markdown
<a id="fs-MainHeader"></a>Size: 32 bytes. Byte order: big endian. Offsets are counted from the start of the structure.

| Offset | Size | Name | Type | Notes |
|---:|---:|---|---|---|
| 0 | 4 | `magic` | `i32` | MCCS as ASCII. Always `0x4d434353`. |
| 4 | 4 | `headerVersion` | `i32` | The version the file was last saved in. Range: 1 to 3. |
| 12 | 8 | `mcVersion` | [`FixedString7`](#fs-FixedString7) | |
| 21 | 5 | `nbtAddress` | [`BlockAddress`](#fs-BlockAddress) | The world NBT block; 0 for none. Patched in place at file offset 21. |
```

### Offsets and sizes

The numbers are worked out from the types, not written by hand.

- **Size** is the size of the field when it is there: `4`, `1..5` (a varint), `8+` (at least 8), `10..44`. A size that
  depends on other fields is the expression, in code font (`compressedLength`, `count * width`). The size of the struct
  counts a conditional field as `0..max`.
- **Offset** is counted from the start of the structure. It is exact while every field before it is always there and has
  one size. After the first field that is conditional or has a range, the offset is `-`, or "after `x`" with
  `offsets=relative`. The Offset column is left out when fewer than two rows have an exact offset, unless you ask for it
  with `columns` or `offsets=always`.
- A string with a `max` is at most `max` characters of the encoding's widest character, but never more bytes than its
  length prefix can say: with a `u8` prefix and `max: 100` in `mutf8` the size is `1..256`, not `1..301`.
- `align` fields get an exact size when the offset where they start is exact: padding to 512 bytes after 51 bytes is
  461 bytes. A `max` on an `align` field limits the content before the padding, not the padding.
- Virtual fields are not stored: size 0, no offset, and they do not move the following fields.
- Enums, bit fields and aliases take the size of their wire type. An enum without a type is a `varuint32`, so `1..5`.
- Bit structs count in bits: `bit` is 1, `{uint: n}` is n, `{bitvar: 3}` is `4..44` (a group of 3 bits and one more
  bit per group, at most 32 bits of value unless `max` says otherwise).
- Native types have the minimum size their plugin gives (`0+` without the plugin).
- Types that contain each other are measured together, so every definition has the same size in every document.

Row names are the identifiers of the fields (`names=title` shows titles). Numbers are decimal (`base=hex` shows `0x1c`
for offsets and sizes). Generated words and numbers do not depend on the culture of the machine.

### The type column

Types are written like in the DSL: `i32`, `varint32`, `string(ascii, 16)`, `sized(T)`, `bits(T)`, `uint(3, excess 4)`,
`T[count]`, `T?`. A named definition that some document has is a link to its table. Arguments longer than 40 characters
are shown as `...`; `fulltypes=true` keeps them. Native types are not definitions, so they are never linked.

### The notes column

Notes are the field's `doc` (its `title` when there is no `doc`), followed by sentences the tool derives, always in this order.

| Source | Text |
|---|---|
| `if` | Only present if `expr`. |
| `const` | Always `value`. (in the base it is written in) |
| `computed`, `virtual`, `verify` | Computed: `expr`. Not stored. Checked when reading. |
| `min`, `max` | Range: a to b. At least a. At most b. |
| `minItems`, `maxItems`, a string's `max` | At least n items. At most n items. At most n characters. |
| `T?` | A presence byte (`bool`) comes first. (`T??` says it once, for all levels.) |
| `sized` with a fill and a check | The rest of the region is filled with `0x..`. Other bytes are an error, a warning or ignored. |
| `align` | Padding up to a multiple of N bytes, counted from the start of the structure. |
| `bits(T)` | Bit stream, most significant bit first. The last byte is padded. |
| `until`, `total` | Elements follow until one satisfies `expr` (it is included). Elements follow until their weights add up to `expr`. |
| An external tag | The case is chosen by `expr`. |

`default`, `minLength`, `maxLength`, `pattern` and `skipCodegen` are hints for the editor and the generators and are not
documented. Prose in a `doc` should describe a field, not repeat what the table derives (offset, size, condition,
range). The first sentence of a definition's `doc` (its `title` without a `doc`) is its summary in an `index`.

A variant with a tag of its own says which type the tag has. A variant without one gets its tag from the field that uses
it (`tag: kind` at the use site); its facts then say "Used by" and list those fields. The option `cases=expand` also writes a
table for the payload of each case, with the tag as the first row of a bit variant.

## Templates

### Files and output

```
my-format/
  my-format.fstudio.yaml
  docs/Overview.fsdoc.md        a template: makes generated/docs/Overview.md
  docs/guide/Chunks.fsdoc.md    makes generated/docs/guide/Chunks.md
  docs/_notes.md                a partial: only used through fs:include
  generated/docs/Overview.md    generated, starts with the marker
```

- The templates are the files matching `sources` (default `docs/**/*.fsdoc.md`, relative to the project folder). A file
  whose name starts with `_` is a partial and no document. A pattern starting with `!` excludes.
- The output file is the template's path below the part of the pattern before the first wildcard (`docs/`), with
  `.fsdoc.md` replaced by `.md`. Subfolders are kept. Two templates that make the same file are an error.
- Templates, partials and output are always inside the project folder. Keep the output in a folder of its own (as
  `generated/docs`): with the same folder for both, the documents are written next to the templates. Nothing is lost
  that way (templates have no marker, so they are never replaced or deleted), but the folder gets crowded.
- Every generated file starts with `<!-- format-studio:generated from docs/Overview.fsdoc.md. Edit that file, not this
  one. -->`. Like for other generators, a file without the marker is never overwritten or deleted.
- The documents are made whole from the template and the definitions, in a fixed order, with LF line breaks and no
  date or version. A second run writes nothing. A hand edit of a generated file is found by `--check`.
- A template is copied as it is, with one exception: a line that is only a directive. A directive in a code fence
  (` ``` ` or `~~~`), in a list or quote, or indented by four spaces or more is text.
- To get a link to `generated/docs/Chunks.md` from the repository's front page, copy the file there by hand. Format
  Studio writes only into the target's folder.

### Directives

A directive is one line: `<!-- fs:NAME arg arg key=value key="value with spaces" -->`. Names are lower case. Unknown
directives and options, bad values and unknown types are errors with the file and line.

| Directive | |
|---|---|
| `fs:layout Name [Name ...] [options]` | The layout block of each definition, a table by default. Names are resolved like type references (`Chunk`, `minecraft.BlockPos`) |
| `fs:remaining [options]` | An entry (heading, description, table) for every definition that no `layout` places, no `skip` leaves out and no earlier `remaining` took |
| `fs:skip Name-or-glob ...` | Definitions that are deliberately not documented: no output, no warning |
| `fs:include path [shift=N]` | The expanded content of another markdown file, relative to the including file. `shift` moves its headings down by N levels, also those that generated entries make; a heading written as text over `===` or `---` becomes a `#` heading when it is shifted. Loops and nesting over 16 deep are errors |
| `fs:index [kind=a,b] [scope=all\|document] [order=...] [names=...]` | A bullet list of links with the first sentence of each definition's `doc`. `scope=all` (default) lists the definitions of every document, `scope=document` those of this one |
| `fs:conventions` | A paragraph from the project's defaults: byte order, the length prefix, the string encoding, the padding check |

Options of `layout` and `remaining`:

| Option | Meaning |
|---|---|
| `as=table\|entry` | Only the table, or a heading with the description and the table. `layout` makes tables, `remaining` entries |
| `level=1..6` | Heading level of an entry; the headings of expanded cases are one level below. Default 3 |
| `doc=true\|false` | Put the description above the table (entries do by default) |
| `columns=offset,size,...` | The columns of struct tables, in any order |
| `names=name\|title` | Show identifiers or titles |
| `offsets=auto\|always\|none\|relative` | The offset column policy |
| `base=dec\|hex` | The base of offsets and sizes |
| `fulltypes=true` | Do not shorten long type arguments |
| `alias=auto\|rows\|paragraph` | How aliases of strings and bytes are shown |
| `cases=link\|expand` | Also write a table per variant case |
| `hide=a,b` | Leave fields out of the table. Their sizes still count for the offsets of the others |

Options of `remaining` and `index` that pick definitions:

| Option | Meaning |
|---|---|
| `kind=packet,struct,variant,enum,bitfield,alias` | Only these kinds |
| `match=glob`, `exclude=glob` | Globs (`*`, `**`, `?`) on the name, the qualified name or the project-relative path of the file the definition is in (`types/journal/**`). Comma separated |
| `order=name\|source` | By name, or by the file and then the name |
| `libraries=true` | Also definitions of libraries (`remaining` only) |
| `group=none\|kind` | `remaining` only: subheadings Packets, Structs, Variants, Enums, Bit fields and Aliases, one level above `level` |

Options of the directives override those of the target. A definition that two `layout` directives name is
written twice, with its anchor only the first time in a document. Definitions of libraries are documented only when named
or with `libraries=true`.

### Inline references

In the prose of a template, three references are replaced by numbers worked out from the definitions, so hand-written
facts do not drift:

| Reference | Result |
|---|---|
| `[[size:Name]]`, `[[size:Name.field]]` | The size of a definition or field, when it is exact (bits for a bit structure) |
| `[[offset:Name.field]]` | The exact offset of a field from the start of the structure |
| `[[value:Name.field]]` | The `const` value of a field, in the base it is written in |

```markdown
The header is [[size:MainHeader]] bytes long and starts with [[value:MainHeader.magic]].
```

A reference that cannot be worked out (the size is not exact, the field does not exist) is an error, not text. They
are not replaced in code fences, code spans and in the `doc` of definitions. `\[[` writes `[[`.

## Links and anchors

Every definition has an anchor, `<a id="fs-Qualified-Name"></a>` (dots become dashes), in its heading or in the first
line of its block. Types in tables link to the table of the definition in the same document when there is one,
otherwise to its first document in the order of the template paths (`Other.md#fs-X`, as a relative link). A definition that
no document has is shown without a link. Anchors do not depend on how the markdown renderer makes heading ids.

## Mistakes in a document

A template with an error does not make a document at all: a half written document would replace a good one. The error
is printed as `docs/Overview.fsdoc.md:12:1: error: Unknown type 'Nope'`, the exit code is 1, the other documents are still
written, and the file of the broken one stays as it was (the generator marks it as retained: it is neither rewritten nor
deleted nor reported by `--check`). The others are made as if the broken document was not there: it takes no definition
from their `fs:remaining`, claims none with `layout` or `skip`, and nothing links to it or lists its definitions in an
`index`. Definitions that only the broken document had are then reported as in no document (not when every document is
broken, where the errors say what is wrong).
If the templates themselves cannot be read (a pattern in `sources` that matches no file, a bad option), no document is
written or deleted.

Definitions in no document give one warning that lists the first 20 names. With `complete: true` it is an error.
`fs:remaining` that matches nothing is only reported as information.

## Options of the target

```yaml
codegen:
  - name: docs
    generator: markdown
    output: generated/docs
    options:
      sources: [docs/**/*.fsdoc.md]
      names: name
      offsets: auto
      complete: true
```

| Option | Default | Meaning |
|---|---|---|
| `sources` | `docs/**/*.fsdoc.md` | Template globs, relative to the project folder |
| `columns` | all, offset only when useful | Columns of struct tables |
| `names` | `name` | `name` or `title` |
| `order` | `name` | The order of `remaining` and `index`: `name` or `source` |
| `offsets` | `auto` | `auto`, `always`, `none`, `relative` |
| `base` | `dec` | `dec` or `hex` |
| `fulltypes` | `false` | Keep long type arguments |
| `complete` | `false` | Definitions in no document are an error |

`format-studio generators --verbose` lists them too. The `output` of a target is required in the project file, as for every
generator.

## Checking the tables

`docs verify` encodes random values of each struct with the simulator, decodes them with the byte tree and checks every
table against what it finds: the size is within the range and equals the exact size, a row with an exact offset starts
there, rows that are not in the value have no bytes. A size that is an expression (`count * 36`) is worked out from the decoded values and must give the size of the bytes. Structs that cannot be checked (those that use a native type without its plugin, or for which no random value can be made) are reported as skipped and never count as passed. A name that is no struct is a usage error. In your own tests:

```csharp
var result = LayoutVerifier.Check(FormatProject.Load("path/to/project"), iterations: 50, seed: 1);
Assert.True(result.Ok, string.Join("\n", result.Failures));
```

CI needs only `format-studio generate --check` (or `docs --check`) to keep committed documents up to date, and
`format-studio docs verify` when you want to prove the numbers.

## Limits and follow-ups

- The tables describe a structure as it is written. A struct whose layout depends on a condition has one table with the
  condition in Notes; views for each value of a condition are not made.
- Descriptions of parameters (`params`) and `since` versions have no keys of their own: put them into `doc`.
- A markdown preview in the web UI, a table of contents directive and examples (hex of a sample value) are not part of
  this version.
- Format Studio makes the generated files only. Copying them next to other documents of a repository is a manual step.

The test project `tests/docs` has templates for every directive and their generated output; it is also a good starting
point.
