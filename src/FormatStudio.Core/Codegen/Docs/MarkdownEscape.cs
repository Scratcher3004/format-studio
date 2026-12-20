using System.Text;

namespace FormatStudio.Codegen.Docs;

/// <summary>
/// Text for markdown documents: line endings, code spans, and the escaping that table cells need. Everything here is a pure function
/// of its arguments, so that a document is the same on every machine.
/// </summary>
public static class MarkdownEscape
{
    /// <summary>
    /// Line endings as LF, tabs as four spaces, no spaces at the end of a line and none around the text. Definition files may have
    /// CRLF line endings, documents never have.
    /// </summary>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\t", "    ").Split('\n').Select(line => line.TrimEnd());
        return string.Join("\n", lines).Trim('\n', ' ');
    }

    /// <summary>
    /// A code span. Its fence is one backtick longer than the longest run in the text; text that starts or ends with a backtick (or
    /// with spaces on both ends) is padded with a space. In a table cell a pipe is escaped, in the span too.
    /// </summary>
    public static string CodeSpan(string text, bool cell = true)
    {
        text = text.Replace("\r\n", "\n").Replace('\r', '\n').Replace('\n', ' ').Replace("\t", "    ");
        if (cell) text = text.Replace("|", "\\|");
        var longest = 0;
        var run = 0;
        foreach (var c in text)
        {
            run = c == '`' ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }

        var fence = new string('`', longest + 1);
        var pad = text.StartsWith('`') || text.EndsWith('`') || (text.Length > 1 && text.StartsWith(' ') && text.EndsWith(' ')) ? " " : "";
        return fence + pad + text + pad + fence;
    }

    /// <summary>
    /// The description of a definition as paragraphs of markdown, as the author wrote it (a description is markdown). A code fence
    /// that is not closed is closed at the end, so that it can't swallow what a document has after the description.
    /// </summary>
    public static string Block(string? text)
    {
        var normalized = Normalize(text);
        char? fence = null;
        var length = 0;
        foreach (var line in normalized.Split('\n'))
        {
            var trimmed = line.TrimStart(' ');
            if (line.Length - trimmed.Length > 3 || trimmed.Length < 3 || trimmed[0] is not ('`' or '~')) continue;
            var run = RunLength(trimmed, 0, trimmed[0]);
            if (run < 3) continue;
            if (fence == null)
            {
                // A backtick fence cannot have a backtick in its info text.
                if (trimmed[0] == '`' && trimmed.IndexOf('`', run) >= 0) continue;
                (fence, length) = (trimmed[0], run);
            }
            else if (trimmed[0] == fence && run >= length && trimmed[run..].Trim().Length == 0)
            {
                fence = null;
            }
        }

        return fence is { } open ? normalized + "\n" + new string(open, length) : normalized;
    }

    /// <summary>
    /// Inline markdown in a table cell: code spans stay (with their pipes escaped), outside of them pipes, <c>&lt;</c> and
    /// <c>&gt;</c> are escaped and line breaks become <c>&lt;br&gt;</c> (an empty line <c>&lt;br&gt;&lt;br&gt;</c>).
    /// </summary>
    public static string Cell(string? text) => Inline(Normalize(text), cell: true);

    /// <summary>Inline text with its code spans; in a table cell <paramref name="cell"/> also escapes pipes and turns line breaks into tags.</summary>
    private static string Inline(string text, bool cell)
    {
        var result = new StringBuilder();
        for (var i = 0; i < text.Length;)
        {
            var c = text[i];
            switch (c)
            {
                case '`':
                {
                    var run = RunLength(text, i, '`');
                    var close = FindClosing(text, i + run, run);
                    if (close < 0)
                    {
                        // No closing fence: the backticks are text. Each one is escaped, so that it can't pair with a code span
                        // that a generated sentence puts after it in the same cell.
                        for (var k = 0; k < run; k++) result.Append("\\`");
                        i += run;
                        break;
                    }

                    result.Append(text, i, run)
                        .Append(cell ? text[(i + run)..close].Replace("\n", " ").Replace("\\|", "|").Replace("|", "\\|") : text[(i + run)..close].Replace("\n", " "))
                        .Append(text, close, run);
                    i = close + run;
                    break;
                }
                case '\\' when i + 1 < text.Length && text[i + 1] == '\n':
                    // A backslash at the end of a line is a line break in markdown; in a cell it is the break (a backslash in front of <br> would show it as text).
                    result.Append(cell ? "<br>" : "\\\n");
                    i += 2;
                    break;
                case '\\' when i + 1 < text.Length && !char.IsAsciiLetterOrDigit(text[i + 1]) && text[i + 1] is > ' ' and < '\u007f':
                    // An escaped character is text: it does not start a code span, and < and > stay escaped for HTML.
                    result.Append(text[i + 1] switch
                    {
                        '<' => "&lt;",
                        '>' => "&gt;",
                        var escaped => "\\" + escaped,
                    });
                    i += 2;
                    break;
                case '|' when cell:
                    result.Append("\\|");
                    i++;
                    break;
                case '<':
                    result.Append("&lt;");
                    i++;
                    break;
                case '>':
                    result.Append("&gt;");
                    i++;
                    break;
                case '\n' when cell:
                    result.Append("<br>");
                    i++;
                    break;
                default:
                    result.Append(c);
                    i++;
                    break;
            }
        }

        return result.ToString();
    }

    private static int RunLength(string text, int start, char c)
    {
        var end = start;
        while (end < text.Length && text[end] == c) end++;
        return end - start;
    }

    /// <summary>The start of the next run of exactly <paramref name="length"/> backticks, or -1.</summary>
    private static int FindClosing(string text, int from, int length)
    {
        for (var i = from; i < text.Length;)
        {
            if (text[i] != '`')
            {
                i++;
                continue;
            }

            var run = RunLength(text, i, '`');
            if (run == length) return i;
            i += run;
        }

        return -1;
    }

    /// <summary>
    /// The text of a heading: one line; code spans stay, and outside of them <c>&lt;</c> and <c>&gt;</c> are escaped so that a title
    /// is never read as HTML.
    /// </summary>
    public static string Heading(string text) => Inline(Normalize(text).Replace('\n', ' '), cell: false);
}
