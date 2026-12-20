using System.Globalization;
using FormatStudio.Model;

namespace FormatStudio.Layout;

/// <summary>The unit sizes and offsets are counted in: bytes, or bits for the types made of bits (they are only read inside a bit region).</summary>
public enum LayoutUnit
{
    Bytes,
    Bits,
}

/// <summary>
/// How much room a value takes: at least <see cref="Min"/> and at most <see cref="Max"/> (null when nothing bounds it), in the
/// unit of the layout. <see cref="Expression"/> is the size as an expression when it depends on a value (<c>count * 4</c>); the
/// bounds are then still the proven ones.
/// </summary>
public readonly record struct SizeRange(long Min, long? Max, string? Expression = null)
{
    public static SizeRange Zero { get; } = Exact(0);

    /// <summary>Always the same size, with no expression.</summary>
    public bool IsExact => Max == Min && Expression == null;

    public bool IsBounded => Max != null;

    /// <summary>Whether the minimum is so large that it was cut off at the greatest number there is (e.g. nested arrays of billions of items).</summary>
    public bool IsSaturated => Min == long.MaxValue;

    public static SizeRange Exact(long size) => new(size, size);

    public static SizeRange AtLeast(long min) => new(min, null);

    /// <summary>The range from <paramref name="min"/> to <paramref name="max"/>; a maximum below the minimum (an invalid definition) is raised to it.</summary>
    public static SizeRange Between(long min, long max) => new(min, Math.Max(min, max));

    /// <summary>A size that is the given expression, within the bounds.</summary>
    public static SizeRange Symbolic(string expression, long min = 0, long? max = null) => new(min, max, expression);

    /// <summary>The sum of two sizes; the result has no expression, since it isn't one value any more.</summary>
    public SizeRange Plus(SizeRange other) =>
        new(Saturate(Min, other.Min), Max is { } a && other.Max is { } b && a <= long.MaxValue - b ? a + b : null);

    /// <summary>The size of <paramref name="count"/> values of this size.</summary>
    public SizeRange Times(long count) => new(Multiply(Min, count) ?? long.MaxValue, Max is { } max ? Multiply(max, count) : null);

    /// <summary>The smallest range that contains both.</summary>
    public SizeRange Hull(SizeRange other) =>
        new(Math.Min(Min, other.Min), Max is { } a && other.Max is { } b ? Math.Max(a, b) : null);

    /// <summary>The size of something that may be missing: the same at most, but also nothing.</summary>
    public SizeRange OrAbsent() => new(0, Max);

    private static long Saturate(long a, long b) => a > long.MaxValue - b ? long.MaxValue : a + b;

    private static long? Multiply(long a, long b)
    {
        try
        {
            return checked(a * b);
        }
        catch (OverflowException)
        {
            return null;
        }
    }

    /// <summary>
    /// The text of the size: <c>4</c>, <c>1..5</c>, <c>8+</c>, or the expression (without code formatting, which is up to
    /// the one who shows it).
    /// </summary>
    public string Text(NumberBase numberBase = NumberBase.Decimal) => Expression ?? PlainText(numberBase);

    /// <summary>The numbers of the size without its expression.</summary>
    public string PlainText(NumberBase numberBase = NumberBase.Decimal) => Max switch
    {
        null when IsSaturated => "huge",
        null => LayoutNumbers.Format(Min, numberBase) + "+",
        var max when max == Min => LayoutNumbers.Format(Min, numberBase),
        var max => LayoutNumbers.Format(Min, numberBase) + ".." + LayoutNumbers.Format(max.Value, numberBase),
    };

    public override string ToString() => Text();
}

/// <summary>Numbers as the layout documents write them. Always the invariant culture.</summary>
public static class LayoutNumbers
{
    public static string Format(long value, NumberBase numberBase) =>
        Format(value < 0 ? (ulong)(-(value + 1)) + 1 : (ulong)value, value < 0, numberBase);

    /// <summary>A number above <see cref="long.MaxValue"/>, such as the value of a <c>u64</c> constant, in the given base.</summary>
    public static string Format(ulong value, NumberBase numberBase) => Format(value, false, numberBase);

    private static string Format(ulong magnitude, bool negative, NumberBase numberBase)
    {
        var sign = negative ? "-" : "";
        return numberBase switch
        {
            NumberBase.Hex => sign + "0x" + magnitude.ToString("x", CultureInfo.InvariantCulture),
            NumberBase.Binary => sign + "0b" + Convert.ToString((long)magnitude, 2),
            _ => sign + magnitude.ToString(CultureInfo.InvariantCulture),
        };
    }

    /// <summary>A decimal such as a minimum or maximum, without trailing zeros; integers in the given base.</summary>
    public static string Format(decimal value, NumberBase numberBase)
    {
        if (value == decimal.Truncate(value) && value >= long.MinValue && value <= long.MaxValue) return Format((long)value, numberBase);
        if (value == decimal.Truncate(value) && value > long.MaxValue && value <= ulong.MaxValue) return Format((ulong)value, numberBase);
        return value.ToString("0.#############################", CultureInfo.InvariantCulture);
    }
}
