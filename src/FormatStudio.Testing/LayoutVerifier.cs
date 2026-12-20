using System.Globalization;
using System.Text.Json.Nodes;
using FormatStudio.Expressions;
using FormatStudio.Layout;
using FormatStudio.Model;
using FormatStudio.Natives;
using FormatStudio.Projects;
using FormatStudio.Simulation;

namespace FormatStudio.Testing;

/// <summary>What <see cref="LayoutVerifier.Check"/> found.</summary>
/// <param name="Failures">One message per mismatch between the layout analyzer and the simulator.</param>
/// <param name="Skipped">The structs that couldn't be checked, each with the reason (a native type without its plugin, no value that fits, ...).</param>
/// <param name="Checked">The structs that were checked.</param>
public sealed record LayoutVerification(IReadOnlyList<string> Failures, IReadOnlyList<string> Skipped, int Checked)
{
    public bool Ok => Failures.Count == 0;
}

/// <summary>
/// Checks the layouts of <see cref="LayoutAnalyzer"/> against the simulator: random values of each struct are encoded and decoded, and the
/// offsets and sizes the analyzer gives (exact numbers and intervals) must agree with the spans of the decoded values. This is
/// what makes the numbers of a generated document trustworthy.
/// </summary>
public static class LayoutVerifier
{
    private const string WrapperName = "FsLayoutWrapper";

    /// <param name="types">The names of the structs to check; null for all structs of the project.</param>
    /// <param name="iterations">The random values per struct (at least 1).</param>
    /// <exception cref="FormatDefinitionException">A name in <paramref name="types"/> that is no struct, or fewer than one iteration.</exception>
    public static LayoutVerification Check(FormatProject project, IReadOnlyCollection<string>? types = null, int iterations = 20, int seed = 1)
    {
        if (iterations < 1) throw new FormatDefinitionException($"The number of iterations must be at least 1, not {iterations}");
        var analyzer = new LayoutAnalyzer(project);
        var failures = new List<string>();
        var skipped = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var checkedCount = 0;
        var all = project.Types.Values.Concat(project.Modules.Values.SelectMany(m => m.Types.Values)).ToList();
        foreach (var name in types ?? [])
        {
            if (all.OfType<StructDef>().Any(s => s.Name == name || s.QualifiedName == name)) continue;
            var other = all.FirstOrDefault(d => d.Name == name || d.QualifiedName == name);
            throw new FormatDefinitionException(other == null
                ? $"Unknown type '{name}'"
                : $"{other.QualifiedName} is {(other.Kind is "enum" or "alias" ? "an" : "a")} {other.Kind}, not a struct: only structs have a layout to check");
        }

        var structs = all.OfType<StructDef>()
            .Where(s => types == null || types.Contains(s.Name) || types.Contains(s.QualifiedName))
            .OrderBy(s => s.QualifiedName, StringComparer.Ordinal);
        foreach (var definition in structs)
        {
            if (UnavailableNative(project, definition) is { } native)
            {
                skipped.Add($"{definition.QualifiedName}: uses the native type {native}, which has no plugin");
                continue;
            }

            var layout = analyzer.Of(definition);
            var verified = 0;
            string? reason = null;
            for (var i = 0; i < iterations; i++)
            {
                var random = new Random(Simulator.FuzzSeed(seed, definition.QualifiedName, i));
                if (Arguments(project, definition, random) is not { } arguments)
                {
                    reason = "it has a parameter that is neither an integer nor a bool";
                    break;
                }

                var reference = new NamedRef(definition.QualifiedName, Args: arguments);
                var wrapped = layout.Unit == LayoutUnit.Bits;
                var type = wrapped ? new NamedRef(WrapperName) : (TypeRef)reference;
                var inProject = wrapped ? project.With(Wrapper(reference)) : project;
                var codec = new Codec(inProject);
                try
                {
                    var value = new RandomValues(inProject, Simulator.FuzzSeed(seed, definition.QualifiedName, i)).Generate(type);
                    var encoded = codec.Encode(type, value);
                    if (!encoded.Success)
                    {
                        reason = $"no random value could be encoded: {encoded.Diagnostics.First(d => d.Severity == Severity.Error).Message}";
                        continue;
                    }

                    var decoded = codec.Decode(type, encoded.Bytes);
                    if (!decoded.Success)
                    {
                        Fail($"{definition.QualifiedName}: the simulator can't decode its own bytes ({decoded.Diagnostics.First(d => d.Severity == Severity.Error).Message}) for {arguments.Count} arguments {string.Join(", ", arguments)}");
                        continue;
                    }

                    verified++;
                    Compare(definition, layout, decoded, encoded.Bytes.Length, wrapped, arguments, Fail, inProject);
                }
                catch (NoRandomValueException e)
                {
                    reason = e.Message;
                }
                catch (Exception e) when (e is FormatDefinitionException or ExprException or InvalidOperationException)
                {
                    reason = e.Message;
                }
            }

            if (verified > 0) checkedCount++;
            else skipped.Add($"{definition.QualifiedName}: {reason ?? "no value was checked"}");
        }

        return new LayoutVerification(failures, skipped, checkedCount);

        void Fail(string message)
        {
            if (seen.Add(message)) failures.Add(message);
        }
    }

    /// <summary>A struct that holds a bit region around the type, so that a type made of bits can be decoded.</summary>
    private static StructDef Wrapper(NamedRef inner)
    {
        var wrapper = new StructDef { Name = WrapperName };
        wrapper.Fields.Add(new FieldDef { Name = "v", Type = new BitRegionRef(inner) });
        return wrapper;
    }

    /// <summary>The arguments for the parameters of a struct: small numbers and bools; null when a parameter has another type.</summary>
    private static IReadOnlyList<string>? Arguments(FormatProject project, StructDef definition, Random random)
    {
        var arguments = new List<string>();
        foreach (var parameter in definition.Params)
        {
            switch (project.Unalias(parameter.Type))
            {
                case PrimitiveRef { Kind: PrimitiveKind.Bool }:
                    arguments.Add(random.Next(2) == 0 ? "false" : "true");
                    break;
                case PrimitiveRef primitive when Primitives.IsInteger(primitive.Kind):
                    arguments.Add(random.Next(Primitives.IsSigned(primitive.Kind) ? 1 : 0, 9).ToString(CultureInfo.InvariantCulture));
                    break;
                default:
                    return null;
            }
        }

        return arguments;
    }

    /// <summary>Checks the spans of one decoded value against the layout (internal, so that tests can show what a failing check says).</summary>
    internal static void Compare(StructDef definition, StructLayout layout, DecodeResult decoded, int length, bool wrapped,
        IReadOnlyList<string> arguments, Action<string> fail, FormatProject? project = null)
    {
        var root = decoded.Root;
        var consumed = decoded.Consumed;
        // The decoded value of the struct: the fields that were read, as properties.
        var values = wrapped ? (decoded.Value as JsonObject)?["v"] as JsonObject : decoded.Value as JsonObject;
        var where = $"{definition.QualifiedName}{(arguments.Count > 0 ? $"({string.Join(", ", arguments)})" : "")}";
        // Sizes that are expressions (`count * 36`) are worked out in the scope of the decoded struct and must give the size the span has.
        var context = project != null && values != null ? new ValueContext(project, false) : null;
        var scope = context != null ? new StructScope(context, definition, values!, null,
            context.Arguments(new NamedRef(definition.QualifiedName, Args: arguments), definition, null)) : null;
        SpanNode node;
        long baseBit = 0;
        long totalSize = length;
        if (wrapped)
        {
            // The struct is the content of the region: its fields count from the first bit of the region.
            node = root.Children.FirstOrDefault(c => c.Name == "v")?.Children.FirstOrDefault(c => c.Name == "content")
                ?? throw new InvalidOperationException("The bit region has no content node");
            baseBit = node.BitOffset ?? 0;
            totalSize = node.BitLength ?? 0;
        }
        else
        {
            node = root;
        }

        if (consumed != length) fail($"{where}: the decoder read {consumed} of {length} bytes");
        Within(layout.Total, totalSize, $"{where}: the total size", fail, layout.Total.IsExact);

        var byName = node.Children.GroupBy(c => c.Name).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        foreach (var row in layout.Rows)
        {
            byName.TryGetValue(row.Name, out var child);
            if (row.Virtual)
            {
                if (child != null) fail($"{where}: {row.Name} is virtual, but it has a span");
                continue;
            }

            if (child == null)
            {
                if (!row.Conditional) fail($"{where}: {row.Name} is not conditional, but it has no span");
                continue;
            }

            // A row that the decoder skipped (its condition was false) has no property in the value, and so must have no span.
            // Rows that never have a property (align) can't be told from the value.
            if (row.Conditional && row.Field is { HasValue: true } && values != null && !values.ContainsKey(row.Name))
                fail($"{where}: {row.Name} is absent in the value, but it has a span");

            var start = wrapped ? (child.BitOffset ?? 0) - baseBit : child.Offset - node.Offset;
            var size = wrapped ? child.BitLength ?? 0 : child.Length;
            if (row.Offset is { } offset && offset != start) fail($"{where}: {row.Name} starts at {start}, the layout says {offset}");
            if (row.After != null)
            {
                // The row it follows is always there, so it always has a span.
                if (!byName.TryGetValue(row.After, out var anchor))
                {
                    fail($"{where}: {row.Name} is said to follow {row.After}, which has no span");
                }
                else
                {
                    var anchorEnd = wrapped ? (anchor.BitOffset ?? 0) - baseBit + (anchor.BitLength ?? 0) : anchor.Offset - node.Offset + anchor.Length;
                    if (anchorEnd + row.AfterDistance != start)
                        fail($"{where}: {row.Name} starts at {start}, but after {row.After} + {row.AfterDistance} it would be {anchorEnd + row.AfterDistance}");
                }
            }

            Within(row.Size, size, $"{where}: the size of {row.Name}", fail, row.Size.IsExact);
            if (row.Size.Expression is { } expression && scope != null) Evaluated(context!.Evaluator, scope, expression, size, $"{where}: the size of {row.Name}", fail);
            if (row.Field?.Type is AlignRef align && !wrapped)
            {
                var from = align.From != null && byName.TryGetValue(align.From, out var origin) ? origin.Offset : node.Offset;
                if ((child.Offset + child.Length - from) % align.To != 0)
                    fail($"{where}: after {row.Name} the data isn't a multiple of {align.To} bytes from its start");
            }
        }
    }

    /// <summary>The expression of a size, evaluated for the decoded value: it must be exactly the size of the span.</summary>
    private static void Evaluated(ExprEvaluator evaluator, StructScope scope, string expression, long actual, string what, Action<string> fail)
    {
        if (!Expr.TryParse(expression, out var parsed, out var error))
        {
            fail($"{what} is the expression {expression}, which can't be read: {error}");
            return;
        }

        long expected;
        try
        {
            expected = evaluator.EvaluateLong(parsed!, scope);
        }
        catch (ExprException e)
        {
            fail($"{what} is the expression {expression}, which can't be evaluated: {e.Message}");
            return;
        }

        if (expected != actual) fail($"{what} is {actual}, but the expression {expression} is {expected}");
    }

    private static void Within(SizeRange range, long actual, string what, Action<string> fail, bool exact)
    {
        if (actual < range.Min || range.Max is { } max && actual > max)
            fail($"{what} is {actual}, the layout says {range.PlainText()}");
        else if (exact && actual != range.Min)
            fail($"{what} is {actual}, the layout says exactly {range.Min}");
    }

    /// <summary>The name of a native type without an implementation that the struct uses (also through other definitions), or null.</summary>
    private static string? UnavailableNative(FormatProject project, StructDef definition)
    {
        var seen = new HashSet<TypeDef>(ReferenceEqualityComparer.Instance);
        return Of(definition);

        string? Of(TypeDef current)
        {
            if (!seen.Add(current)) return null;
            return current switch
            {
                StructDef structDef => structDef.Fields.Select(f => In(f.Type)).FirstOrDefault(n => n != null),
                VariantDef variant => (variant.Tag != null ? [variant.Tag] : Enumerable.Empty<TypeRef>()).Concat(variant.Cases.Where(c => c.Type != null).Select(c => c.Type!))
                    .Select(In).FirstOrDefault(n => n != null),
                AliasDef alias => In(alias.Target),
                _ => null,
            };
        }

        string? In(TypeRef type)
        {
            switch (type)
            {
                case NativeRef native:
                    if (project.Natives.Find(native.Name) is DeclaredNative { Implementation: null }) return native.Name;
                    return native.Types.OfType<TypeRef>().Select(In).FirstOrDefault(n => n != null);
                case ArrayRef array:
                    return In(array.Element);
                case MapRef map:
                    return In(map.Key) ?? In(map.Value);
                case OptionalRef optional:
                    return In(optional.Inner);
                case SizedRef sized:
                    return In(sized.Inner);
                case BitRegionRef region:
                    return In(region.Inner);
                case NamedRef named:
                    return project.Find(named.Name) is { } definition ? Of(definition) : null;
                default:
                    return null;
            }
        }
    }
}
