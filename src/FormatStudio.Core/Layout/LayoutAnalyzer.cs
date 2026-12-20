using System.Numerics;
using System.Text.RegularExpressions;
using FormatStudio.Model;
using FormatStudio.Projects;
using FormatStudio.Simulation;
using FormatStudio.Validation;

namespace FormatStudio.Layout;

/// <summary>
/// Works out where the fields of a structure lie and how big they are, from the definitions alone: exact numbers while every
/// value of the type has the same shape, intervals (<c>1..5</c>, <c>8+</c>) or expressions (<c>count * 4</c>) otherwise. Documents
/// use it for their layout tables; the simulator checks it (see <c>LayoutVerifier</c> in FormatStudio.Testing).
/// </summary>
/// <remarks>
/// <para>
/// The layout of a definition is worked out once and kept, so one analyzer is meant for one project in one state. Definitions that
/// contain each other (a tree whose nodes hold trees) are worked out together: the sizes of such a group start as unknown and are
/// improved round by round, until a round changes nothing. The smallest size is then the smallest of the values that can be
/// written at all. A definition that no finite value has (a struct that contains itself without a way out) counts as <c>0+</c> where
/// it is used. The upper bound of a type that contains itself is open. The result for a definition is the same in whatever order the
/// definitions are asked for. The work grows with the size of a group (one pass over the group per round, and at most its size plus
/// two rounds), not with the number of ways through it.
/// </para>
/// </remarks>
public sealed partial class LayoutAnalyzer(FormatProject project)
{
    private readonly Domains _domains = new(project);

    /// <summary>The finished layouts: <see cref="StructLayout"/>, <see cref="VariantLayout"/> and <see cref="AliasLayout"/>.</summary>
    private readonly Dictionary<TypeDef, object> _done = new(ReferenceEqualityComparer.Instance);

    /// <summary>The stand-ins for the layouts of the group that is being worked out.</summary>
    private readonly Dictionary<TypeDef, object> _assumed = new(ReferenceEqualityComparer.Instance);

    /// <summary>The size of a definition the way users of it see it: the whole, and the part without a tag of its own (see <see cref="VariantLayout.Payload"/>).</summary>
    private readonly record struct Shape(SizeRange Total, SizeRange Payload);

    /// <summary>The size that no value has. A definition in a group starts with it, and every size that is found beats it.</summary>
    private static Shape Unreachable { get; } = new(new SizeRange(long.MaxValue, null), new SizeRange(long.MaxValue, null));

    private static Shape ShapeOf(object layout) => layout switch
    {
        StructLayout structLayout => new Shape(structLayout.Total, structLayout.Total),
        VariantLayout variant => new Shape(variant.Total, variant.Payload),
        AliasLayout alias => new Shape(alias.Size, alias.Size),
        _ => throw new InvalidOperationException($"Not a layout: {layout}"),
    };

    private object Layout(TypeDef definition)
    {
        if (_done.TryGetValue(definition, out var known)) return known;
        if (_assumed.TryGetValue(definition, out var assumed)) return assumed;
        foreach (var (members, cyclic) in Components(definition)) Solve(members, cyclic);
        return _done[definition];
    }

    private object Build(TypeDef definition) => definition switch
    {
        StructDef structDef => BuildStruct(structDef),
        VariantDef variant => BuildVariant(variant),
        AliasDef alias => BuildAlias(alias),
        _ => throw new InvalidOperationException($"{definition.Name} has no layout of this kind"),
    };

    /// <summary>A layout that only has the given sizes: what a definition of the group that is being worked out counts as.</summary>
    private object Stand(TypeDef definition, Shape shape) => definition switch
    {
        StructDef structDef => new StructLayout(structDef, UnitOf(structDef), [], shape.Total),
        VariantDef variant => new VariantLayout(variant, UnitOf(variant), null, [], shape.Total, [], shape.Payload),
        AliasDef alias => new AliasLayout(alias, UnitOf(alias), shape.Total, []),
        _ => throw new InvalidOperationException($"{definition.Name} has no layout of this kind"),
    };

    /// <summary>
    /// Works out the layouts of definitions that all contain each other (or of one that contains itself). Every round builds each
    /// of them from the sizes the previous round gave the others; the first round starts from sizes that no value has. That is
    /// the way to the smallest value that exists (like the shortest way through a graph), and it settles after at most as many
    /// rounds as there are definitions. If it did not, the group would count as <c>0+</c>, which is always right.
    /// </summary>
    private void Solve(List<TypeDef> members, bool cyclic)
    {
        if (!cyclic)
        {
            _done[members[0]] = Build(members[0]);
            return;
        }

        members.Sort((a, b) => string.CompareOrdinal(a.QualifiedName, b.QualifiedName));
        var shapes = Map(members, _ => Unreachable);
        Dictionary<TypeDef, object> results;
        try
        {
            var settled = false;
            for (var round = 0; round < members.Count + 2 && !settled; round++)
            {
                foreach (var member in members) _assumed[member] = Stand(member, shapes[member]);
                var next = Map(members, m => ShapeOf(Build(m)));
                settled = members.All(m => next[m] == shapes[m]);
                shapes = next;
            }

            // A definition that no finite value has counts as 0+ (and all of them do when the rounds did not settle).
            foreach (var member in members)
            {
                var shape = settled ? shapes[member] : Unreachable;
                shapes[member] = new Shape(Unbound(shape.Total), Unbound(shape.Payload));
            }

            foreach (var member in members) _assumed[member] = Stand(member, shapes[member]);
            results = Map(members, Build);
        }
        finally
        {
            foreach (var member in members) _assumed.Remove(member);
        }

        foreach (var (member, layout) in results) _done[member] = layout;
    }

    private static SizeRange Unbound(SizeRange size) => size.IsSaturated ? size with { Min = 0 } : size;

    private static Dictionary<TypeDef, T> Map<T>(IEnumerable<TypeDef> members, Func<TypeDef, T> value)
    {
        var result = new Dictionary<TypeDef, T>(ReferenceEqualityComparer.Instance);
        foreach (var member in members) result[member] = value(member);
        return result;
    }

    private static List<TypeDef> Distinct(IEnumerable<TypeDef> definitions)
    {
        var seen = new HashSet<TypeDef>(ReferenceEqualityComparer.Instance);
        return definitions.Where(seen.Add).ToList();
    }

    private sealed class WalkFrame(TypeDef node, List<TypeDef> edges)
    {
        public TypeDef Node => node;
        public List<TypeDef> Edges => edges;
        public int Next { get; set; }
    }

    /// <summary>
    /// The groups of definitions that contain each other, reachable from the definition and not worked out yet. A group comes
    /// after all the groups it contains (Tarjan's algorithm, without recursion, so that a chain of any length is fine).
    /// </summary>
    private List<(List<TypeDef> Members, bool Cyclic)> Components(TypeDef root)
    {
        var index = new Dictionary<TypeDef, int>(ReferenceEqualityComparer.Instance);
        var low = new Dictionary<TypeDef, int>(ReferenceEqualityComparer.Instance);
        var onStack = new HashSet<TypeDef>(ReferenceEqualityComparer.Instance);
        var stack = new Stack<TypeDef>();
        var walk = new Stack<WalkFrame>();
        var result = new List<(List<TypeDef>, bool)>();

        void Enter(TypeDef node)
        {
            index[node] = low[node] = index.Count;
            stack.Push(node);
            onStack.Add(node);
            var edges = Distinct(Dependencies(node).Where(d => !_done.ContainsKey(d) && !_assumed.ContainsKey(d)));
            walk.Push(new WalkFrame(node, edges));
        }

        Enter(root);
        while (walk.Count > 0)
        {
            var frame = walk.Peek();
            var node = frame.Node;
            if (frame.Next < frame.Edges.Count)
            {
                var edge = frame.Edges[frame.Next++];
                if (!index.ContainsKey(edge)) Enter(edge);
                else if (onStack.Contains(edge)) low[node] = Math.Min(low[node], index[edge]);
                continue;
            }

            walk.Pop();
            if (walk.Count > 0)
            {
                var parent = walk.Peek().Node;
                low[parent] = Math.Min(low[parent], low[node]);
            }

            if (low[node] != index[node]) continue;
            var members = new List<TypeDef>();
            TypeDef member;
            do
            {
                member = stack.Pop();
                onStack.Remove(member);
                members.Add(member);
            }
            while (!ReferenceEquals(member, node));

            result.Add((members, members.Count > 1 || frame.Edges.Contains(node, ReferenceEqualityComparer.Instance)));
        }

        return result;
    }

    /// <summary>The definitions whose sizes the layout of a definition is made of (those that <see cref="Size"/> asks for).</summary>
    private IEnumerable<TypeDef> Dependencies(TypeDef definition) => definition switch
    {
        StructDef structDef => structDef.Fields.Where(f => !f.Virtual).SelectMany(f => Needs(f.Type)),
        VariantDef variant => (variant.Tag != null ? Needs(variant.Tag) : []).Concat(variant.Cases.Where(c => c.Type != null).SelectMany(c => Needs(c.Type!))),
        AliasDef alias => Needs(alias.Target),
        _ => [],
    };

    private IEnumerable<TypeDef> Needs(TypeRef type) => type switch
    {
        ArrayRef { Length.Kind: LengthKind.Fixed or LengthKind.Expression or LengthKind.Until } array => Needs(array.Element),
        MapRef { Length.Kind: LengthKind.Fixed } map => Needs(map.Key).Concat(Needs(map.Value)),
        OptionalRef optional => Needs(optional.Inner),
        BitRegionRef region => Needs(region.Inner),
        NamedRef named when project.Find(named.Name) is StructDef or VariantDef or AliasDef => [project.Find(named.Name)!],
        _ => [],
    };

    [GeneratedRegex("^[A-Za-z0-9_.]+$")]
    private static partial Regex SimpleRegex();

    public FormatProject Project => project;

    /// <summary>Whether the definition is made of bits, counted in bits and only read inside a bit region.</summary>
    public LayoutUnit UnitOf(TypeDef definition) => definition is not (EnumDef or BitfieldDef) && _domains.Of(definition) == TypeDomain.Bit
        ? LayoutUnit.Bits
        : LayoutUnit.Bytes;

    /// <summary>The size of a value of the definition: that of its layout.</summary>
    public SizeRange SizeOf(TypeDef definition) => definition switch
    {
        StructDef structDef => Of(structDef).Total,
        EnumDef enumDef => Of(enumDef).Size,
        BitfieldDef bitfield => Of(bitfield).Size,
        VariantDef variant => Of(variant).Total,
        AliasDef alias => Of(alias).Size,
        _ => SizeRange.AtLeast(0),
    };

    /// <summary>The size of a value of the type, in bytes or (<see cref="LayoutUnit.Bits"/>) in bits for the types made of bits.</summary>
    public SizeRange SizeOf(TypeRef type, LayoutUnit unit = LayoutUnit.Bytes) => Size(type, unit == LayoutUnit.Bits);

    // ------------------------------------------------------------------ structs

    public StructLayout Of(StructDef definition) => (StructLayout)Layout(definition);

    private StructLayout BuildStruct(StructDef definition)
    {
        var unit = UnitOf(definition);
        var bits = unit == LayoutUnit.Bits;
        var rows = new List<LayoutRow>();
        var cursor = new Cursor();
        var starts = new Dictionary<string, long?>(StringComparer.Ordinal);
        var total = SizeRange.Zero;
        foreach (var field in definition.Fields)
        {
            var conditional = field.If != null;
            if (field.Virtual)
            {
                rows.Add(new LayoutRow(field.Name, field, field.Type, LinkOf(field.Type), null, null, 0, SizeRange.Zero, conditional, field.If, true, RowKind.Virtual));
                continue;
            }

            var kind = RowKind.Field;
            SizeRange size;
            if (field.Type is AlignRef align)
            {
                kind = RowKind.Align;
                size = AlignSize(align, cursor, starts);
            }
            else
            {
                size = Size(field.Type, bits);
            }

            rows.Add(new LayoutRow(field.Name, field, field.Type, LinkOf(field.Type), cursor.Offset, cursor.After, cursor.Distance, size, conditional, field.If, false, kind));
            starts[field.Name] = cursor.Offset;
            cursor.Advance(field.Name, size, conditional);
            if (field.Type is AlignRef { From: null } padding && !conditional)
            {
                total = AlignTotal(total, padding);
                // However long the content was, the next row starts at the same place when only one number of steps is possible.
                if (total.IsExact && cursor.Offset == null) cursor.Restart(total.Min);
            }
            else
            {
                total = total.Plus(conditional ? size.OrAbsent() : size);
            }
        }

        return new StructLayout(definition, unit, rows, total);
    }

    /// <summary>
    /// The padding of an align field: exact when its start is known (counted from the start of the struct, or of the field it
    /// names), else anything below a whole step.
    /// </summary>
    private static SizeRange AlignSize(AlignRef align, Cursor cursor, Dictionary<string, long?> starts)
    {
        // A step below 1 is not valid (the validator says so); it pads nothing.
        if (align.To < 1) return SizeRange.Zero;
        long? start = cursor.Offset;
        if (align.From != null)
            start = cursor.Offset is { } current && starts.TryGetValue(align.From, out var from) && from is { } fromStart ? current - fromStart : null;
        return start is { } known ? SizeRange.Exact(Codec.AlignPadding(known, align.To)) : SizeRange.Between(0, Math.Max(0, align.To - 1));
    }

    /// <summary>
    /// The size of a struct up to and including an align field that counts from the start of the struct: a whole number of steps,
    /// from the one that holds the least content to the one that holds the most (the content is limited by <c>max</c>, and the
    /// padding is not part of it).
    /// </summary>
    private static SizeRange AlignTotal(SizeRange before, AlignRef align)
    {
        if (align.To < 1) return before;
        long? most = before.Max;
        if (align.Max is { } limit) most = Math.Min(most ?? long.MaxValue, Math.Max(0L, limit));
        var least = RoundUp(before.Min, align.To) ?? long.MaxValue;
        return new SizeRange(least, most is { } top ? Math.Max(RoundUp(top, align.To) ?? long.MaxValue, least) : null);
    }

    private static long? RoundUp(long value, int step)
    {
        var rest = value % step;
        if (rest == 0) return value;
        return value <= long.MaxValue - (step - rest) ? value + step - rest : null;
    }

    /// <summary>
    /// Where the next row starts: exact while every row before is there in every value and has the same size. Else after the
    /// last row that is always there (and not a conditional one, which may be missing), plus the exact sizes since; when a
    /// conditional row lies between, there is nothing to say but that it depends.
    /// </summary>
    private sealed class Cursor
    {
        public long? Offset { get; private set; } = 0;

        /// <summary>The row the next one follows, when <see cref="Offset"/> is not known; null for the start and after a conditional row.</summary>
        public string? After { get; private set; }

        public long Distance { get; private set; }

        public void Advance(string name, SizeRange size, bool conditional)
        {
            if (!conditional && size.IsExact)
            {
                if (Offset is { } offset)
                {
                    if (Add(offset, size.Min) is { } end)
                    {
                        Offset = end;
                        return;
                    }
                }
                else if (After == null)
                {
                    // The start depends on a row that may be missing: there is nothing to count from.
                    return;
                }
                else if (Add(Distance, size.Min) is { } distance)
                {
                    Distance = distance;
                    return;
                }

                // A number that does not fit makes this row the one to count from.
            }

            Offset = null;
            After = conditional ? null : name;
            Distance = 0;
        }

        /// <summary>Counts from a known place again (after padding to a whole number of steps that has only one possible length).</summary>
        public void Restart(long offset)
        {
            Offset = offset;
            After = null;
            Distance = 0;
        }

        private static long? Add(long a, long b) => a <= long.MaxValue - b ? a + b : null;
    }

    private TypeDef? LinkOf(TypeRef type) => type is NamedRef named ? project.Find(named.Name) : null;

    // ------------------------------------------------------------------ enums, bit fields

    public EnumLayout Of(EnumDef definition) => new(definition, definition.Type, Size(definition.Type, false));

    public BitfieldLayout Of(BitfieldDef definition)
    {
        var baseBits = Primitives.Bits(definition.Base.Kind);
        var members = Bitfields.Layout(definition)
            .Select(entry => new BitfieldRow(entry.Member.Name, entry.Member, entry.Shift + entry.Member.Bits - 1, entry.Shift))
            .OrderByDescending(row => row.High)
            .ToList();
        var rows = new List<BitfieldRow>();
        var next = baseBits - 1;
        foreach (var row in members)
        {
            if (row.High < next) rows.Add(new BitfieldRow("(unused)", null, next, row.High + 1));
            rows.Add(row);
            next = row.Low - 1;
        }

        if (next >= 0) rows.Add(new BitfieldRow("(unused)", null, next, 0));
        return new BitfieldLayout(definition, Size(definition.Base, false), baseBits, rows);
    }

    // ------------------------------------------------------------------ variants

    public VariantLayout Of(VariantDef definition) => (VariantLayout)Layout(definition);

    private VariantLayout BuildVariant(VariantDef definition)
    {
        var unit = UnitOf(definition);
        var bits = unit == LayoutUnit.Bits;
        SizeRange? tag = definition.Tag != null ? Size(definition.Tag, bits) : null;
        var cases = definition.Cases
            .Select(c => new VariantCaseRow(c, c.Type != null ? Size(c.Type, bits) : SizeRange.Zero, c.Type != null ? LinkOf(c.Type) : null))
            .ToList();
        var payload = cases.Count == 0 ? SizeRange.Zero : cases.Select(c => c.Size).Aggregate((a, b) => a.Hull(b));
        return new VariantLayout(definition, unit, tag, cases, (tag ?? SizeRange.Zero).Plus(payload), Users(definition), payload);
    }

    /// <summary>The fields that use the variant with a tag of their own (<c>{type: X, tag: kind}</c>).</summary>
    private List<VariantUse> Users(VariantDef variant)
    {
        var owners = project.Types.Values.Concat(project.Modules.Values.SelectMany(m => m.Types.Values))
            .OfType<StructDef>()
            .OrderBy(s => s.QualifiedName, StringComparer.Ordinal);
        var uses = new List<VariantUse>();
        foreach (var owner in owners)
        {
            foreach (var field in owner.Fields)
            {
                foreach (var tag in TagsFor(field.Type, variant)) uses.Add(new VariantUse(owner, field, tag));
            }
        }

        return uses;
    }

    private IEnumerable<string> TagsFor(TypeRef type, VariantDef variant) => type switch
    {
        NamedRef { Tag: { } tag } named when ReferenceEquals(project.Find(named.Name), variant) => [tag],
        ArrayRef array => TagsFor(array.Element, variant),
        OptionalRef optional => TagsFor(optional.Inner, variant),
        SizedRef sized => TagsFor(sized.Inner, variant),
        MapRef map => TagsFor(map.Key, variant).Concat(TagsFor(map.Value, variant)),
        BitRegionRef region => TagsFor(region.Inner, variant),
        _ => [],
    };

    // ------------------------------------------------------------------ aliases

    public AliasLayout Of(AliasDef definition) => (AliasLayout)Layout(definition);

    private AliasLayout BuildAlias(AliasDef definition)
    {
        var unit = UnitOf(definition);
        return new AliasLayout(definition, unit, Size(definition.Target, unit == LayoutUnit.Bits), Decompose(definition.Target));
    }

    /// <summary>
    /// The parts of a string, byte string or sized region that has no fields of its own: its length, characters (or bytes) and
    /// fill, as synthetic rows. Empty for every other type.
    /// </summary>
    public IReadOnlyList<LayoutRow> Decompose(TypeRef type)
    {
        var cursor = new Cursor();
        var rows = new List<LayoutRow>();
        switch (type)
        {
            case SizedRef { Fill: not null, Length.Kind: LengthKind.Fixed } sized when HasPrefix(sized.Inner):
            {
                AddParts(sized.Inner, rows, cursor, sized.Length.Fixed);
                var used = rows.Aggregate(SizeRange.Zero, (sum, row) => sum.Plus(row.Size));
                var fill = SizeRange.Between(Math.Max(0, sized.Length.Fixed - (used.Max ?? sized.Length.Fixed)), Math.Max(0, sized.Length.Fixed - used.Min));
                AddRow(rows, cursor, "(fill)", sized, fill, SyntheticRole.Fill);
                return rows;
            }
            case var plain when HasPrefix(plain):
                AddParts(plain, rows, cursor, null);
                return rows;
            default:
                return [];
        }
    }

    private static bool HasPrefix(TypeRef type) => type is StringRef { Length.Kind: LengthKind.Default or LengthKind.Prefix }
        or BytesRef { Length.Kind: LengthKind.Default or LengthKind.Prefix };

    /// <summary>The length and the content of a string or byte string; <paramref name="region"/> is the size of the sized region it is in, when known.</summary>
    private void AddParts(TypeRef type, List<LayoutRow> rows, Cursor cursor, long? region)
    {
        var length = type is StringRef str ? str.Length : ((BytesRef)type).Length;
        var prefix = length.Prefix ?? project.Defaults.Length;
        long? maxBytes = type is StringRef { Max: { } max } s ? MaxBytes(s, max) : null;
        // The content can't be longer than what the region leaves behind the shortest length prefix.
        if (region is { } room) maxBytes = Math.Min(maxBytes ?? long.MaxValue, Math.Max(0, room - PrefixRange(prefix, null).Min));
        maxBytes = FitsPrefix(prefix, maxBytes);
        AddRow(rows, cursor, "(length)", type, PrefixRange(prefix, maxBytes), SyntheticRole.Length, maxBytes);
        AddRow(rows, cursor, type is StringRef ? "(characters)" : "(content)", type,
            maxBytes is { } most ? SizeRange.Between(0, most) : SizeRange.AtLeast(0), type is StringRef ? SyntheticRole.Characters : SyntheticRole.Content);
    }

    private static void AddRow(List<LayoutRow> rows, Cursor cursor, string name, TypeRef type, SizeRange size, SyntheticRole role, long? limit = null)
    {
        rows.Add(new LayoutRow(name, null, type, null, cursor.Offset, cursor.Offset == null ? cursor.After : null, cursor.Offset == null ? cursor.Distance : 0,
            size, false, null, false, RowKind.Synthetic, role, limit));
        cursor.Advance(name, size, false);
    }

    // ------------------------------------------------------------------ sizes of types

    private SizeRange Size(TypeRef type, bool bits)
    {
        switch (type)
        {
            case PrimitiveRef primitive:
                return PrimitiveSize(primitive.Kind);
            case FixedPointRef fixedPoint:
                return PrimitiveSize(fixedPoint.Base.Kind);
            case StringRef str:
                return StringSize(str);
            case BytesRef bytes:
                return BytesSize(bytes);
            case ArrayRef array:
                return ArraySize(array, bits);
            case MapRef map:
                return MapSize(map, bits);
            case OptionalRef optional:
            {
                var inner = Size(optional.Inner, bits);
                return new SizeRange(1, inner.Max is { } max ? max + 1 : null);
            }
            case SizedRef sized:
                return sized.Length.Kind switch
                {
                    LengthKind.Fixed => SizeRange.Exact(Math.Max(0, sized.Length.Fixed)),
                    LengthKind.Expression => SizeRange.Symbolic(sized.Length.Expression!),
                    LengthKind.Default or LengthKind.Prefix => Prefixed(sized.Length.Prefix ?? project.Defaults.Length, SizeRange.AtLeast(0), null),
                    LengthKind.Zero => SizeRange.AtLeast(1),
                    _ => SizeRange.AtLeast(0),
                };
            case AlignRef align:
                return SizeRange.Between(0, Math.Max(0, align.To - 1));
            case BitRef:
                return SizeRange.Exact(1);
            case BitIntRef bitInt:
                return bitInt.LiteralWidth is { } width
                    ? SizeRange.Exact(Math.Max(0, width))
                    : SizeRange.Symbolic(bitInt.WidthExpr, bitInt.Signed ? 1 : 0, 64);
            case BitVarRef bitVar:
                return BitVarSize(bitVar);
            case BitRegionRef region:
                return RegionSize(region, Size(region.Inner, true));
            case NativeRef native:
                return SizeRange.AtLeast(NativeMinSize(native));
            case NamedRef named:
                return NamedSize(named, bits);
            default:
                return SizeRange.AtLeast(0);
        }
    }

    /// <summary>Groups of <c>group</c> bits, each with a continuation bit: at least one, and as many as the greatest value takes.</summary>
    private static SizeRange BitVarSize(BitVarRef bitVar)
    {
        // A group of no bits is not valid (the validator says so); there is nothing to say about its size.
        if (bitVar.Group < 1) return SizeRange.AtLeast(0);
        var groups = Math.Max(1L, ((long)bitVar.Max + bitVar.Group - 1) / bitVar.Group);
        return SizeRange.Between(bitVar.Group + 1L, (bitVar.Group + 1L) * groups);
    }

    private static SizeRange PrimitiveSize(PrimitiveKind kind) => Primitives.IsVariable(kind)
        ? SizeRange.Between(1, Primitives.Bits(kind) <= 32 ? 5 : 10)
        : SizeRange.Exact(Primitives.MinWireSize(kind));

    private long NativeMinSize(NativeRef native)
    {
        try
        {
            var bound = project.Bind(native);
            return bound.Type.MinSize(bound.Args);
        }
        catch (Exception e) when (e is FormatDefinitionException or ArgumentException or KeyNotFoundException or InvalidOperationException)
        {
            return 0;
        }
    }

    private SizeRange NamedSize(NamedRef named, bool bits)
    {
        switch (project.Find(named.Name))
        {
            case EnumDef enumDef:
                return Size(named.As ?? enumDef.Type, false);
            case BitfieldDef bitfield:
                return Size(bitfield.Base, false);
            case StructDef structDef:
                return Of(structDef).Total;
            case VariantDef variant:
                // A tag at the use site replaces the one of the variant: the codec never reads or writes that one then.
                return named.Tag != null ? Of(variant).Payload : Of(variant).Total;
            case AliasDef alias:
                return Of(alias).Size;
            default:
                return SizeRange.AtLeast(0);
        }
    }

    /// <summary>The most bytes the characters of a string can take.</summary>
    private long? MaxBytes(StringRef str, int maxCharacters)
    {
        var encoding = str.Encoding ?? project.Defaults.String;
        return Math.Max(0, (long)maxCharacters) * Strings.MaxBytesPerUnit(encoding);
    }

    private SizeRange StringSize(StringRef str)
    {
        long? maxBytes = str.Max is { } max ? MaxBytes(str, max) : null;
        var content = maxBytes is { } most ? SizeRange.Between(0, most) : SizeRange.AtLeast(0);
        return str.Length.Kind switch
        {
            LengthKind.Fixed => SizeRange.Exact(Math.Max(0, str.Length.Fixed)),
            // `max` limits the characters, not the field: a padded or terminated field is as long as the expression says.
            LengthKind.Expression => SizeRange.Symbolic(str.Length.Expression!, 0, str.Padding == StringPadding.None ? maxBytes : null),
            LengthKind.Zero => maxBytes is { } limit ? SizeRange.Between(1, limit + 1) : SizeRange.AtLeast(1),
            LengthKind.Default or LengthKind.Prefix => Prefixed(str.Length.Prefix ?? project.Defaults.Length, content, maxBytes),
            _ => content,
        };
    }

    private SizeRange BytesSize(BytesRef bytes) => bytes.Length.Kind switch
    {
        LengthKind.Fixed => SizeRange.Exact(Math.Max(0, bytes.Length.Fixed)),
        LengthKind.Expression => SizeRange.Symbolic(bytes.Length.Expression!),
        LengthKind.Zero => SizeRange.AtLeast(1),
        LengthKind.Default or LengthKind.Prefix => Prefixed(bytes.Length.Prefix ?? project.Defaults.Length, SizeRange.AtLeast(0), null),
        _ => SizeRange.AtLeast(0),
    };

    private SizeRange ArraySize(ArrayRef array, bool bits)
    {
        // The element is only measured where its size counts (see Needs): a list with a length prefix has any number of them.
        return array.Length.Kind switch
        {
            LengthKind.Fixed => Repeat(Size(array.Element, bits), Math.Max(0, array.Length.Fixed)),
            LengthKind.Expression => RepeatExpression(Size(array.Element, bits), array.Length.Expression!),
            LengthKind.Default or LengthKind.Prefix => Prefixed(array.Length.Prefix ?? project.Defaults.Length, SizeRange.AtLeast(0), null),
            LengthKind.Until => SizeRange.AtLeast(Size(array.Element, bits).Min),
            LengthKind.Zero => SizeRange.AtLeast(1),
            _ => SizeRange.AtLeast(0),
        };
    }

    private SizeRange MapSize(MapRef map, bool bits)
    {
        return map.Length.Kind switch
        {
            LengthKind.Fixed => Repeat(Size(map.Key, bits).Plus(Size(map.Value, bits)), Math.Max(0, map.Length.Fixed)),
            LengthKind.Default or LengthKind.Prefix => Prefixed(map.Length.Prefix ?? project.Defaults.Length, SizeRange.AtLeast(0), null),
            _ => SizeRange.AtLeast(0),
        };
    }

    /// <summary><paramref name="count"/> values of a size; with an expression as the size, the count times it.</summary>
    private static SizeRange Repeat(SizeRange element, long count)
    {
        if (element.Expression == null || count == 0) return element.Times(count);
        var times = element.Times(count);
        return times with { Expression = $"{count} * {Parenthesize(element.Expression)}" };
    }

    /// <summary>As many values as the expression says: its value times the size, as an expression.</summary>
    private static SizeRange RepeatExpression(SizeRange element, string count)
    {
        if (element.Expression != null) return SizeRange.Symbolic($"{Parenthesize(count)} * {Parenthesize(element.Expression)}");
        if (!element.IsExact) return SizeRange.AtLeast(0);
        return element.Min switch
        {
            0 => SizeRange.Zero,
            1 => SizeRange.Symbolic(count),
            var size => SizeRange.Symbolic($"{Parenthesize(count)} * {size}"),
        };
    }

    private static string Parenthesize(string expression) => SimpleRegex().IsMatch(expression) ? expression : $"({expression})";

    private SizeRange RegionSize(BitRegionRef region, SizeRange bits)
    {
        // The last byte is padded; with `always` an end on a byte boundary is followed by a whole byte.
        long Bytes(long count) => count == long.MaxValue ? count : region.Always ? count / 8 + 1 : count / 8 + (count % 8 == 0 ? 0 : 1);
        return new SizeRange(Bytes(bits.Min), bits.Max is { } max ? Bytes(max) : null);
    }

    /// <summary>A length prefix and what it counts. <paramref name="maxCount"/> is the greatest value the prefix has to hold, when known.</summary>
    private SizeRange Prefixed(PrimitiveRef prefix, SizeRange content, long? maxCount)
    {
        // A prefix can't describe more than its type holds (a `u8` 255), whatever `max` allows.
        maxCount = FitsPrefix(prefix, maxCount);
        if (content.Max is { } most && maxCount is { } limit && most > limit) content = SizeRange.Between(content.Min, limit);
        return PrefixRange(prefix, maxCount).Plus(content);
    }

    /// <summary>The greatest value a length prefix of this type can hold (the byte count of a prefix that can't hold more).</summary>
    private static long PrefixCapacity(PrimitiveKind kind)
    {
        var bits = Primitives.Bits(kind);
        if (bits >= 64) return long.MaxValue;
        return Primitives.IsSigned(kind) ? (1L << (bits - 1)) - 1 : (1L << bits) - 1;
    }

    private static long? FitsPrefix(PrimitiveRef prefix, long? count) => count is { } value ? Math.Min(value, PrefixCapacity(prefix.Kind)) : null;

    private static SizeRange PrefixRange(PrimitiveRef prefix, long? maxCount)
    {
        if (!Primitives.IsVariable(prefix.Kind)) return SizeRange.Exact(Primitives.MinWireSize(prefix.Kind));
        var cap = Primitives.Bits(prefix.Kind) <= 32 ? 5 : 10;
        return SizeRange.Between(1, maxCount is { } count ? Math.Min(cap, VarintLength(prefix.Kind, count)) : cap);
    }

    /// <summary>The bytes a variable-length integer takes for a value.</summary>
    private static long VarintLength(PrimitiveKind kind, long value)
    {
        var magnitude = (ulong)Math.Max(value, 0);
        if (kind is PrimitiveKind.ZigZag32 or PrimitiveKind.ZigZag64) magnitude <<= 1;
        var bits = magnitude == 0 ? 1 : 64 - BitOperations.LeadingZeroCount(magnitude);
        return (bits + 6) / 7;
    }
}
