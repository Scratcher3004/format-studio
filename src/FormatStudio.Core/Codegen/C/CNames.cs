using FormatStudio.Model;
using FormatStudio.Projects;

namespace FormatStudio.Codegen.C;

/// <summary>
/// The names generated C gives definitions: the project's own are named as they are (after the target's prefix), a
/// library's after the library (<c>geo_Vec3</c>); a C keyword gets an underscore.
/// </summary>
public static class CNames
{
    private static readonly HashSet<string> Keywords =
    [
        "alignas", "alignof", "auto", "bool", "break", "case", "char", "const", "continue", "default", "do", "double", "else", "enum",
        "extern", "false", "float", "for", "goto", "if", "inline", "int", "long", "register", "restrict", "return", "short", "signed",
        "sizeof", "static", "struct", "switch", "true", "typedef", "union", "unsigned", "void", "volatile", "while", "NULL",
        "_Alignas", "_Alignof", "_Atomic", "_Bool", "_Complex", "_Generic", "_Imaginary", "_Noreturn", "_Static_assert", "_Thread_local",
    ];

    /// <summary>A name that isn't a C keyword.</summary>
    public static string Identifier(string name) => Keywords.Contains(name) ? name + "_" : name;

    /// <summary>The C type name of a definition, which is also the name of its files (<c>Name.h</c>, <c>Name.c</c>) and the start of its functions.</summary>
    public static string TypeName(FormatProject project, TypeDef definition, string prefix = "")
    {
        var name = definition.Owner == null
            ? definition.Name
            : $"{Sanitize(project.Settings.Dependencies.FirstOrDefault(d => d.Library == definition.Owner.Name)?.Namespace ?? definition.Owner.Name)}_{definition.Name}";
        return Identifier(prefix + name);
    }

    private static string Sanitize(string text) => System.Text.RegularExpressions.Regex.Replace(text, "[^A-Za-z0-9_]+", "_");
}
