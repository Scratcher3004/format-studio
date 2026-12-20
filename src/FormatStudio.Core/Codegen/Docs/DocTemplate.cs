using System.Text;
using System.Text.RegularExpressions;
using FormatStudio.Model;
using FormatStudio.Projects;

namespace FormatStudio.Codegen.Docs;

/// <summary>A line of a template, with where it came from.</summary>
/// <param name="Where">The file (relative to the project folder, with <c>/</c>) and the line.</param>
/// <param name="Shift">What the files that include this one add to the level of its headings.</param>
public abstract record DocNode(SourceLocation Where, int Shift);

/// <summary>A line of prose, copied as it is (except for references and the level of a heading).</summary>
/// <param name="InFence">Whether the line is in a fenced code block, where nothing is interpreted.</param>
public sealed record ProseLine(SourceLocation Where, int Shift, string Text, bool InFence) : DocNode(Where, Shift);

public sealed record DirectiveOption(string Key, string Value);

/// <summary>A line <c>&lt;!-- fs:name arg key=value --&gt;</c>.</summary>
public sealed record Directive(SourceLocation Where, int Shift, string Name, IReadOnlyList<string> Args, IReadOnlyList<DirectiveOption> Options)
    : DocNode(Where, Shift)
{
    public string? Option(string key) => Options.FirstOrDefault(o => o.Key == key)?.Value;
}

/// <summary>The files of a project that templates read: only inside the project folder, each read once.</summary>
public sealed class DocFiles(FormatProject project)
{
    private readonly Dictionary<string, string> _cache = new(StringComparer.Ordinal);

    public FormatProject Project => project;

    /// <summary>The full path of a path relative to the project folder; throws when it leaves the folder.</summary>
    public string FullPath(string relative)
    {
        var full = project.Sandbox.Check(Path.GetFullPath(relative, project.Directory));
        if (!IsInside(full)) throw new FormatDefinitionException($"The file {relative.Replace('\\', '/')} is outside the project folder");
        return full;
    }

    public bool IsInside(string full)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(project.Directory)) + Path.DirectorySeparatorChar;
        return full.StartsWith(root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    /// <summary>The text of a file, by its path relative to the project folder.</summary>
    public string Read(string relative)
    {
        if (_cache.TryGetValue(relative, out var known)) return known;
        var full = FullPath(relative);
        if (!File.Exists(full)) throw new FileNotFoundException($"The file {relative} doesn't exist", full);
        return _cache[relative] = File.ReadAllText(full);
    }
}

/// <summary>
/// Reads a markdown template: lines of prose, and the directives of <c>&lt;!-- fs:name arg key=value --&gt;</c> lines. A directive is
/// a line of its own (up to three spaces of indent) that holds one comment. Inside a fenced code block, in a list or quote and
/// behind more than three spaces nothing is a directive; those lines are copied.
/// </summary>
public static class DocTemplate
{
    public const int MaxIncludeDepth = 16;

    private static readonly Regex DirectiveLine = new(@"^ {0,3}<!--\s*fs:([a-z]+)(.*?)-->\s*$", RegexOptions.CultureInvariant);
    private static readonly Regex DirectiveStart = new(@"^ {0,3}<!--\s*fs:", RegexOptions.CultureInvariant);
    private static readonly Regex DirectiveAnyCase = new(@"^ {0,3}<!--\s*fs:([A-Za-z]+)(.*?)-->\s*$", RegexOptions.CultureInvariant);
    private static readonly Regex Fence = new(@"^ {0,3}(`{3,}|~{3,})(.*)$", RegexOptions.CultureInvariant);
    private static readonly Regex Heading = new(@"^( {0,3})(#{1,6})(?=[ \t]|$)(.*)$", RegexOptions.CultureInvariant);
    private static readonly Regex SetextUnderline = new(@"^ {0,3}(=+|-+)[ \t]*$", RegexOptions.CultureInvariant);
    // Lines that start a block of their own: a paragraph (and so a heading with an underline) can't begin with them.
    private static readonly Regex BlockStart = new(@"^( {4,}|\t| {0,3}(>|#{1,6}(\s|$)|[-*+](\s|$)|\d{1,9}[.)](\s|$)|<|(-\s*){3,}$|(\*\s*){3,}$|(_\s*){3,}$))", RegexOptions.CultureInvariant);

    private static readonly Regex HeadingOrRule = new(@"^ {0,3}(#{1,6}(\s|$)|(-\s*){3,}$|(\*\s*){3,}$|(_\s*){3,}$)", RegexOptions.CultureInvariant);

    /// <summary>The nodes of one file. Problems go to <paramref name="errors"/> with the line; the line itself is dropped.</summary>
    /// <param name="file">The name of the file as the nodes and errors show it.</param>
    public static List<DocNode> Lex(string text, string file, DiagnosticBag errors)
    {
        var nodes = new List<DocNode>();
        // Only CRLF and CR end a line here: ReplaceLineEndings would also split at U+0085, U+2028, U+2029 and form feeds in pasted prose.
        var lines = text.TrimStart('﻿').Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').ToList();
        if (lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        char? fence = null;
        var fenceLength = 0;
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var where = new SourceLocation(file, i + 1, 1);
            var match = Fence.Match(line);
            if (fence != null)
            {
                if (match.Success && match.Groups[1].Value[0] == fence && match.Groups[1].Length >= fenceLength && match.Groups[2].Value.Trim().Length == 0)
                    fence = null;
                nodes.Add(new ProseLine(where, 0, line, true));
                continue;
            }

            if (match.Success && !(match.Groups[1].Value[0] == '`' && match.Groups[2].Value.Contains('`')))
            {
                fence = match.Groups[1].Value[0];
                fenceLength = match.Groups[1].Length;
                nodes.Add(new ProseLine(where, 0, line, true));
                continue;
            }

            var directive = DirectiveLine.Match(line);
            if (!directive.Success)
            {
                if (DirectiveAnyCase.Match(line) is { Success: true } loose)
                    errors.Error($"The name of a directive is lower case: fs:{loose.Groups[1].Value.ToLowerInvariant()}, not fs:{loose.Groups[1].Value}", where);
                else if (DirectiveStart.IsMatch(line))
                    errors.Error("A directive must be one comment on a line of its own: <!-- fs:name arguments -->", where);
                else
                    nodes.Add(new ProseLine(where, 0, line, false));
                continue;
            }

            if (Tokenize(directive.Groups[2].Value, where, errors) is not { } tokens) continue;
            nodes.Add(new Directive(where, 0, directive.Groups[1].Value, tokens.Positional, tokens.Options));
        }

        return nodes;
    }

    /// <summary>
    /// The nodes of a template with the files it includes expanded in place (the level of their headings shifted by the
    /// <c>shift</c> of the include). Includes that can't be read, loops and includes that are too deep are errors.
    /// </summary>
    /// <param name="relative">The template, relative to the project folder, with <c>/</c>.</param>
    public static List<DocNode> Load(DocFiles files, string relative, DiagnosticBag errors)
    {
        var result = new List<DocNode>();
        Expand(files, relative, 0, null, [], result, errors);
        return result;
    }

    private static void Expand(DocFiles files, string relative, int shift, SourceLocation? from, List<string> stack, List<DocNode> result, DiagnosticBag errors)
    {
        string text;
        try
        {
            text = files.Read(relative);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatDefinitionException)
        {
            errors.Error(e.Message, from ?? new SourceLocation(relative, 1, 1));
            return;
        }

        stack.Add(relative);
        var lexed = Lex(text, relative, errors);
        // A heading with an underline has no #: it is written the other way first, so that its level can be shifted.
        if (shift > 0) lexed = SetextToAtx(lexed);
        foreach (var node in lexed)
        {
            switch (node)
            {
                case Directive { Name: "include" } include:
                    Include(files, include, relative, shift, stack, result, errors);
                    break;
                case ProseLine { InFence: false } prose when shift > 0 && Heading.Match(prose.Text) is { Success: true } heading:
                    var level = heading.Groups[2].Length + shift;
                    if (level > 6)
                    {
                        errors.Error($"The heading would be level {level}; the highest is 6 (shift {shift})", prose.Where);
                        break;
                    }

                    result.Add(prose with { Shift = shift, Text = heading.Groups[1].Value + new string('#', level) + heading.Groups[3].Value });
                    break;
                default:
                    result.Add(node with { Shift = shift });
                    break;
            }
        }

        stack.RemoveAt(stack.Count - 1);
    }

    /// <summary>
    /// Writes the headings that are text over <c>===</c> or <c>---</c> as <c>#</c> and <c>##</c> headings: the lines of the paragraph
    /// become one line of the heading. A paragraph that can't be a heading (a list item or quote with a lazy line, indented code, a
    /// rule) is left as it is.
    /// </summary>
    private static List<DocNode> SetextToAtx(List<DocNode> nodes)
    {
        var result = new List<DocNode>();
        for (var i = 0; i < nodes.Count; i++)
        {
            if (nodes[i] is not ProseLine { InFence: false } underline || SetextUnderline.Match(underline.Text) is not { Success: true } mark)
            {
                result.Add(nodes[i]);
                continue;
            }

            // The paragraph lines just before the underline: the ones already in the result, up to a line that isn't plain text.
            var first = result.Count;
            while (first > 0 && result[first - 1] is ProseLine { InFence: false } previous && previous.Text.Trim().Length > 0)
                first--;
            var run = result.Skip(first).Cast<ProseLine>().ToList();
            // A heading or a rule is one line: the paragraph starts after the last of them. A line with a pipe may be a row of a
            // table, which has no setext heading in it.
            var table = run.Any(line => line.Text.Contains('|'));
            var start = run.FindLastIndex(line => HeadingOrRule.IsMatch(line.Text)) + 1;
            first += start;
            run = run.Skip(start).ToList();
            if (table || run.Count == 0 || run.Any(line => BlockStart.IsMatch(line.Text)))
            {
                result.Add(nodes[i]);
                continue;
            }

            var level = mark.Groups[1].Value[0] == '=' ? 1 : 2;
            var text = string.Join(" ", run.Select(line => line.Text.Trim()));
            result.RemoveRange(first, result.Count - first);
            result.Add(run[0] with { Text = new string('#', level) + " " + text });
        }

        return result;
    }

    private static void Include(DocFiles files, Directive include, string relative, int shift, List<string> stack, List<DocNode> result, DiagnosticBag errors)
    {
        if (include.Args.Count != 1)
        {
            errors.Error("fs:include takes one path: <!-- fs:include path [shift=N] -->", include.Where);
            return;
        }

        var extra = include.Options.FirstOrDefault(o => o.Key != "shift");
        if (extra != null)
        {
            errors.Error($"Unknown option '{extra.Key}' for fs:include (shift)", include.Where);
            return;
        }

        var add = 0;
        if (include.Option("shift") is { } shiftText && !(int.TryParse(shiftText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out add) && add <= 6))
        {
            errors.Error($"The option 'shift' must be a number from 0 to 6, not '{shiftText}'", include.Where);
            return;
        }

        var path = include.Args[0];
        if (path.Length == 0 || path.Contains('\\') || Path.IsPathRooted(path) || path.Contains(':'))
        {
            errors.Error($"The include path '{path}' must be relative to the including file and use / as separator", include.Where);
            return;
        }

        string target;
        try
        {
            // Joined with / so that a message names the same path on every system.
            var folder = (Path.GetDirectoryName(relative) ?? "").Replace('\\', '/');
            var full = files.FullPath(folder.Length == 0 ? path : folder + "/" + path);
            target = files.Project.Relative(full);
        }
        catch (FormatDefinitionException e)
        {
            errors.Error(e.Message, include.Where);
            return;
        }

        if (stack.Contains(target, StringComparer.Ordinal))
        {
            errors.Error($"Includes form a loop: {string.Join(" -> ", stack.SkipWhile(s => s != target).Append(target))}", include.Where);
            return;
        }

        if (stack.Count > MaxIncludeDepth)
        {
            errors.Error($"Includes are nested more than {MaxIncludeDepth} deep", include.Where);
            return;
        }

        Expand(files, target, shift + add, include.Where, stack, result, errors);
    }

    // ------------------------------------------------------------------ arguments

    private static (List<string> Positional, List<DirectiveOption> Options)? Tokenize(string text, SourceLocation where, DiagnosticBag errors)
    {
        var positional = new List<string>();
        var options = new List<DirectiveOption>();
        var i = 0;
        while (true)
        {
            while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
            if (i >= text.Length) return (positional, options);

            var key = KeyAt(text, i);
            if (key != null) i += key.Length + 1;
            string value;
            if (i < text.Length && text[i] == '"')
            {
                if (!Quoted(text, ref i, out value))
                {
                    errors.Error("A quoted value is not closed", where);
                    return null;
                }

                if (i < text.Length && !char.IsWhiteSpace(text[i]))
                {
                    errors.Error("A quoted value must be followed by a space", where);
                    return null;
                }
            }
            else
            {
                var start = i;
                while (i < text.Length && !char.IsWhiteSpace(text[i])) i++;
                value = text[start..i];
            }

            if (key == null)
            {
                positional.Add(value);
            }
            else if (options.Any(o => o.Key == key))
            {
                errors.Error($"The option '{key}' is given twice", where);
                return null;
            }
            else
            {
                options.Add(new DirectiveOption(key, value));
            }
        }
    }

    /// <summary>The key of a <c>key=</c> at the position, or null.</summary>
    private static string? KeyAt(string text, int start)
    {
        if (start >= text.Length || !char.IsAsciiLetter(text[start])) return null;
        var end = start;
        while (end < text.Length && (char.IsAsciiLetterOrDigit(text[end]) || text[end] is '_' or '-')) end++;
        return end < text.Length && text[end] == '=' ? text[start..end] : null;
    }

    private static bool Quoted(string text, ref int i, out string value)
    {
        var result = new StringBuilder();
        i++;
        while (i < text.Length)
        {
            var c = text[i++];
            if (c == '"')
            {
                value = result.ToString();
                return true;
            }

            if (c == '\\' && i < text.Length && text[i] is '"' or '\\')
                c = text[i++];
            result.Append(c);
        }

        value = "";
        return false;
    }
}
