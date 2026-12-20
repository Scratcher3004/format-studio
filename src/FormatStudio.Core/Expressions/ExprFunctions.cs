namespace FormatStudio.Expressions;

/// <summary>The functions of the expression language and their argument counts.</summary>
public static class ExprFunctions
{
    /// <summary>The message for a call with a wrong function name or argument count, or null if the call is fine.</summary>
    public static string? Check(string function, int argumentCount)
    {
        var (minimum, maximum) = function switch
        {
            "len" or "bytelen" or "tagof" or "bitlen" => (1, 1),
            "min" or "max" => (2, int.MaxValue),
            "sizeof" or "crc32" => (1, int.MaxValue),
            _ => (-1, -1),
        };
        if (minimum < 0) return $"Unknown function '{function}'";
        if (argumentCount >= minimum && argumentCount <= maximum) return null;
        return maximum == minimum
            ? $"{function} takes {minimum} argument{(minimum == 1 ? "" : "s")}"
            : $"{function} needs at least {minimum} argument{(minimum == 1 ? "" : "s")}";
    }

    /// <summary>
    /// Whether the function takes the names of fields of the struct instead of values (<c>sizeof</c> and <c>crc32</c>): the
    /// arguments are not evaluated, the function looks at the bytes the fields are encoded as.
    /// </summary>
    public static bool TakesFields(string function) => function is "sizeof" or "crc32";
}
