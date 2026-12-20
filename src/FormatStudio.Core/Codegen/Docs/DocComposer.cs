using System.Text;
using System.Text.RegularExpressions;
using FormatStudio.Layout;
using FormatStudio.Model;
using FormatStudio.Projects;

namespace FormatStudio.Codegen.Docs;

/// <summary>One document of a project: a template and the markdown made from it.</summary>
public sealed class DocDocument
{
    internal DocDocument(string? template, string output)
    {
        Template = template;
        Output = output;
    }

    /// <summary>The template, relative to the project folder; null for the document that is made without one.</summary>
    public string? Template { get; }

    /// <summary>The path of the generated file, relative to the output folder.</summary>
    public string Output { get; }

    /// <summary>The generated file with its marker line; null when the document has errors and can't be generated.</summary>
    public string? Content { get; internal set; }

    public DiagnosticBag Errors { get; } = [];

    /// <summary>The definitions the document has, in the order they first appear (by <c>layout</c> and <c>remaining</c>).</summary>
    public IReadOnlyList<TypeDef> Placed => PlacedList;

    internal List<DocNode> Nodes { get; set; } = [];
    internal List<TypeDef> PlacedList { get; } = [];
    internal HashSet<TypeDef> PlacedSet { get; } = new(ReferenceEqualityComparer.Instance);
    internal Dictionary<DocNode, Placement> Taken { get; } = new(ReferenceEqualityComparer.Instance);
}

/// <summary>The definitions a <c>layout</c> or <c>remaining</c> directive puts in a document, and how.</summary>
internal sealed record Placement(List<TypeDef> Definitions, LayoutOptions Options, bool Grouped);

/// <summary>The documents of a project and what is left over.</summary>
public sealed class DocSet
{
    public IReadOnlyList<DocDocument> Documents { get; init; } = [];

    /// <summary>The definitions of the project that no document has and none skips, in the order of the target's <c>order</c>.</summary>
    public IReadOnlyList<TypeDef> Unplaced { get; init; } = [];

    /// <summary>Whether the templates couldn't all be found (a problem with the sources): the documents are not made, and the generated files that are there stay.</summary>
    public bool Incomplete { get; init; }

    public DiagnosticBag Diagnostics { get; } = [];
}

/// <summary>
/// Puts documents together: the templates of a project (markdown with <c>&lt;!-- fs:layout Name --&gt;</c> directives) with the generated
/// layout tables of the definitions. See docs/docs.md. The result is a pure function of the definitions and the template files.
/// </summary>
/// <remarks>
/// Two passes: the templates are read and the definitions each document has are collected (<c>layout</c> by name first, then
/// <c>skip</c>, then <c>remaining</c> in document and line order); then the documents are rendered, so that every link, index and reference
/// knows where a definition is.
/// </remarks>
public sealed class DocComposer
{
    public const string Marker = "<!-- format-studio:generated";
    public const string BuiltInOutput = "Reference.md";

    private static readonly Regex Reference = new(@"\G\[\[(size|offset|value):([A-Za-z_][A-Za-z0-9_.]*)\]\]", RegexOptions.CultureInvariant);
    private static readonly string[] Directives = ["layout", "include", "remaining", "skip", "index", "conventions"];

    private readonly FormatProject _project;
    private readonly DocOptions _options;
    private readonly LayoutMarkdown _markdown;
    private readonly DocFiles _files;
    private readonly List<DocDocument> _documents = [];
    private readonly Dictionary<TypeDef, int> _firstDocument = new(ReferenceEqualityComparer.Instance);
    private readonly DiagnosticBag _diagnostics = [];

    public DocComposer(FormatProject project, DocOptions options)
    {
        _project = project;
        _options = options;
        _markdown = new LayoutMarkdown(project);
        _files = new DocFiles(project);
    }

    /// <summary>
    /// The block of a definition as <c>show --target markdown</c> prints it: an entry with the options of the target, without links, and
    /// with a final line break.
    /// </summary>
    public string Fragment(TypeDef definition) =>
        _markdown.Render(definition, _options.Layout with { Block = LayoutBlock.Entry }, NoLinks.Instance) + "\n";

    // ------------------------------------------------------------------ pass 1

    /// <summary>Reads the templates, places the definitions and renders the documents.</summary>
    public DocSet Compose()
    {
        Discover();
        // Without knowing all the templates nothing can be placed or linked right: the documents found keep what they have, and so do the
        // other generated files.
        if (_diagnostics.HasErrors) return Finish([], _documents, false);

        // A document with errors is not written, so it must not take definitions from the others (`remaining`), claim them (`layout`,
        // `skip`) or be linked to. Which documents have errors does not depend on the others, so they are found in one pass and left out of
        // the next, where the rest is placed and rendered as if they were not there. Their errors stay as that pass found them.
        var sourceDiagnostics = _diagnostics.ToList();
        var broken = new HashSet<DocDocument>(ReferenceEqualityComparer.Instance);
        HashSet<TypeDef> taken, skipped;
        while (true)
        {
            (taken, skipped) = PlaceAndRender(broken);
            var found = _documents.Where(d => !broken.Contains(d) && d.Errors.HasErrors).ToList();
            if (found.Count == 0) break;
            broken.UnionWith(found);
            _diagnostics.Clear();
            _diagnostics.AddRange(sourceDiagnostics);
            foreach (var document in _documents)
            {
                document.PlacedList.Clear();
                document.PlacedSet.Clear();
                document.Taken.Clear();
                document.Content = null;
            }
        }

        // With no document that is written there is nothing to place the definitions in, and the errors say what is wrong.
        var unplaced = _documents.Count == broken.Count
            ? []
            : _project.Types.Values.Where(d => !taken.Contains(d) && !skipped.Contains(d)).OrderBy(d => d, Comparer(_options.Order)).ToList();
        return Finish(unplaced, _documents, true);
    }

    /// <summary>One placement of the definitions in the documents (not in <paramref name="excluded"/>), and the rendering of those documents.</summary>
    private (HashSet<TypeDef> Taken, HashSet<TypeDef> Skipped) PlaceAndRender(HashSet<DocDocument> excluded)
    {
        _firstDocument.Clear();
        var skips = new List<(Directive Directive, Regex[] Patterns, bool[] Hit)>();
        var explicitly = new HashSet<TypeDef>(ReferenceEqualityComparer.Instance);
        var active = _documents.Select((d, i) => (Document: d, Index: i)).Where(x => !excluded.Contains(x.Document)).ToList();
        foreach (var (document, index) in active)
        {
            foreach (var node in document.Nodes.OfType<Directive>())
            {
                switch (node.Name)
                {
                    case "layout":
                        var defined = Layouts(document, node);
                        foreach (var definition in defined.Definitions)
                        {
                            explicitly.Add(definition);
                            Place(document, index, definition);
                        }

                        document.Taken[node] = defined;
                        break;
                    case "skip":
                        var patterns = Skip(document, node);
                        if (patterns != null) skips.Add((node, patterns, new bool[patterns.Length]));
                        break;
                }
            }
        }

        var skipped = new HashSet<TypeDef>(ReferenceEqualityComparer.Instance);
        var universe = Universe(true);
        foreach (var (_, patterns, hit) in skips)
        {
            foreach (var definition in universe)
            {
                for (var p = 0; p < patterns.Length; p++)
                {
                    if (!Matches(patterns[p], definition)) continue;
                    hit[p] = true;
                    skipped.Add(definition);
                }
            }
        }

        foreach (var (directive, patterns, hit) in skips)
        {
            for (var p = 0; p < patterns.Length; p++)
                if (!hit[p]) _diagnostics.Info($"fs:skip {directive.Args[p]} matches no definition", directive.Where);
        }

        var taken = new HashSet<TypeDef>(explicitly, ReferenceEqualityComparer.Instance);
        foreach (var (document, index) in active)
        {
            foreach (var node in document.Nodes.OfType<Directive>().Where(d => d.Name == "remaining"))
            {
                if (Remaining(document, node, taken, skipped) is not { } found) continue;
                foreach (var definition in found.Definitions)
                {
                    taken.Add(definition);
                    Place(document, index, definition);
                }

                document.Taken[node] = found;
                if (found.Definitions.Count == 0) _diagnostics.Info("fs:remaining matches no definition", node.Where);
            }
        }

        foreach (var (document, _) in active) Render(document);
        return (taken, skipped);
    }

    /// <summary>The result: the diagnostics in the order of the files and lines, and the warning about definitions that are in no document.</summary>
    private DocSet Finish(List<TypeDef> unplaced, List<DocDocument> documents, bool complete)
    {
        var set = new DocSet { Documents = documents, Unplaced = unplaced, Incomplete = !complete };
        // The notes about directives (skip and remaining that match nothing) come in the order of the files and lines, not of the passes.
        foreach (var diagnostic in _diagnostics
                     .Select((d, i) => (Diagnostic: d, Index: i))
                     .OrderBy(x => x.Diagnostic.Source?.File, StringComparer.Ordinal)
                     .ThenBy(x => x.Diagnostic.Source?.Line ?? 0)
                     .ThenBy(x => x.Diagnostic.Source?.Column ?? 0)
                     .ThenBy(x => x.Index)
                     .Select(x => x.Diagnostic))
            set.Diagnostics.Add(diagnostic);
        foreach (var document in documents) set.Diagnostics.AddRange(InSourceOrder(document));
        if (unplaced.Count > 0)
        {
            var names = string.Join(", ", unplaced.Take(20).Select(d => d.QualifiedName)) + (unplaced.Count > 20 ? $" and {unplaced.Count - 20} more" : "");
            var message = $"{unplaced.Count} {(unplaced.Count == 1 ? "definition is" : "definitions are")} in no document: {names}";
            if (_options.Complete) set.Diagnostics.Error(message);
            else set.Diagnostics.Warning(message);
        }

        return set;
    }

    /// <summary>The diagnostics of a document by file (its template first), line and column, so that they can be fixed from the top down.</summary>
    private static IEnumerable<Diagnostic> InSourceOrder(DocDocument document) => document.Errors
        .Select((d, i) => (Diagnostic: d, Index: i))
        .OrderBy(x => x.Diagnostic.Source == null ? 1 : 0)
        .ThenBy(x => x.Diagnostic.Source?.File == document.Template ? 0 : 1)
        .ThenBy(x => x.Diagnostic.Source?.File, StringComparer.Ordinal)
        .ThenBy(x => x.Diagnostic.Source?.Line ?? 0)
        .ThenBy(x => x.Diagnostic.Source?.Column ?? 0)
        .ThenBy(x => x.Index)
        .Select(x => x.Diagnostic);

    private void Place(DocDocument document, int index, TypeDef definition)
    {
        if (document.PlacedSet.Add(definition)) document.PlacedList.Add(definition);
        _firstDocument.TryAdd(definition, index);
    }

    // ------------------------------------------------------------------ discovery

    private void Discover()
    {
        var templates = new List<(string Template, string Output)>();
        var errors = _diagnostics;
        if (_project.FilePath == null) return;

        var sources = _options.Sources.Count == 0 ? [DocOptions.DefaultSource] : _options.Sources.ToList();
        var excludes = sources.Where(s => s.StartsWith('!')).Select(s => Normalize(s[1..])).ToList();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in sources.Where(s => !s.StartsWith('!')).Order(StringComparer.Ordinal))
        {
            var pattern = Normalize(source);
            if (pattern.Length == 0 || Path.IsPathRooted(pattern) || pattern.Contains(':') || pattern.Split('/').Contains(".."))
            {
                errors.Error($"The source pattern '{source}' is not inside the project folder");
                continue;
            }

            var prefix = StaticPrefix(pattern);
            var found = FormatProject.Glob(_project.Directory, [pattern], excludes, _project.Sandbox);
            // The default pattern may find nothing (the project gets its built-in document); a pattern that was written must find a template, or
            // a typo in it would replace the documents of the project with the built-in one.
            if (found.Count == 0 && _options.Sources.Count > 0 && FormatProject.Glob(_project.Directory, [pattern], [], _project.Sandbox).Count == 0) errors.Error($"The source pattern '{source}' matches no file");
            foreach (var file in found)
            {
                var relative = _project.Relative(file);
                if (Path.GetFileName(relative).StartsWith('_') || !seen.Add(relative)) continue;
                var inside = relative.StartsWith(prefix, StringComparison.Ordinal) ? relative[prefix.Length..] : Path.GetFileName(relative);
                templates.Add((relative, OutputOf(inside)));
            }
        }

        foreach (var (template, output) in templates.OrderBy(t => t.Template, StringComparer.Ordinal))
        {
            var document = new DocDocument(template, output);
            _documents.Add(document);
            document.Nodes = DocTemplate.Load(_files, template, document.Errors);
            if (StartsWithMarker(template)) document.Errors.Error("A template can't start with the marker of generated files", new SourceLocation(template, 1, 1));
        }

        foreach (var group in _documents.GroupBy(d => d.Output, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
        {
            foreach (var document in group)
                document.Errors.Error($"The templates {string.Join(" and ", group.Select(d => d.Template))} make the same document {group.Key}", new SourceLocation(document.Template!, 1, 1));
        }

        // With problems in the sources the templates may be missing, which is no reason to replace the documents by the built-in one.
        if (_documents.Count == 0 && _project.Types.Count > 0 && !errors.HasErrors)
        {
            var builtIn = new DocDocument(null, BuiltInOutput);
            _documents.Add(builtIn);
            builtIn.Nodes = BuiltInNodes();
        }
    }

    private bool StartsWithMarker(string template)
    {
        try
        {
            return _files.Read(template).TrimStart('﻿').StartsWith(Marker, StringComparison.Ordinal);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatDefinitionException)
        {
            return false;
        }
    }

    /// <summary>
    /// The nodes of the document without a template. The name and description of the project are copied as they are (the lines are
    /// marked as literal), so that a description with a line like a directive or a reference is text, not an instruction.
    /// </summary>
    private List<DocNode> BuiltInNodes()
    {
        const string file = "(built-in template)";
        var nodes = new List<DocNode>();
        var line = 0;
        SourceLocation Next() => new(file, ++line, 1);
        nodes.Add(new ProseLine(Next(), 0, "# " + MarkdownEscape.Heading(_project.Settings.Name), true));
        nodes.Add(new ProseLine(Next(), 0, "", true));
        if (MarkdownEscape.Block(_project.Settings.Description) is { Length: > 0 } description)
        {
            foreach (var text in description.Split('\n')) nodes.Add(new ProseLine(Next(), 0, text, true));
            nodes.Add(new ProseLine(Next(), 0, "", true));
        }

        nodes.Add(new Directive(Next(), 0, "index", [], []));
        nodes.Add(new ProseLine(Next(), 0, "", true));
        nodes.Add(new Directive(Next(), 0, "remaining", [], [new DirectiveOption("group", "kind"), new DirectiveOption("level", "3")]));
        return nodes;
    }

    private static string Normalize(string pattern)
    {
        pattern = pattern.Replace('\\', '/');
        while (pattern.StartsWith("./", StringComparison.Ordinal)) pattern = pattern[2..];
        return pattern;
    }

    /// <summary>The folders of a glob in front of the first one with a wildcard: <c>docs/</c> for <c>docs/**/*.fsdoc.md</c>.</summary>
    internal static string StaticPrefix(string pattern)
    {
        var parts = pattern.Split('/');
        return string.Concat(parts.Take(parts.Length - 1).TakeWhile(p => p.IndexOfAny(['*', '?', '[', '{']) < 0).Select(p => p + "/"));
    }

    /// <summary>The path of the document of a template path (inside its prefix): <c>.fsdoc.md</c> becomes <c>.md</c>.</summary>
    internal static string OutputOf(string path) =>
        path.EndsWith(".fsdoc.md", StringComparison.Ordinal) ? path[..^".fsdoc.md".Length] + ".md" : path;

    // ------------------------------------------------------------------ definitions and selections

    /// <summary>The definitions of the project, and of its libraries when asked, ordinal by qualified name.</summary>
    private List<TypeDef> Universe(bool libraries) =>
        (libraries ? _project.Types.Values.Concat(_project.Modules.Values.SelectMany(m => m.Types.Values)) : _project.Types.Values)
        .OrderBy(d => d.QualifiedName, StringComparer.Ordinal).ToList();

    private static IComparer<TypeDef> Comparer(DocOrder order) => order == DocOrder.Source
        ? System.Collections.Generic.Comparer<TypeDef>.Create((a, b) =>
        {
            var byFile = string.CompareOrdinal(a.Source?.File ?? "", b.Source?.File ?? "");
            return byFile != 0 ? byFile : string.CompareOrdinal(a.QualifiedName, b.QualifiedName);
        })
        : System.Collections.Generic.Comparer<TypeDef>.Create((a, b) => string.CompareOrdinal(a.QualifiedName, b.QualifiedName));

    private static string KindOf(TypeDef definition) => definition is StructDef { IsPacket: true } ? "packet" : definition.Kind;

    /// <summary>A glob: <c>*</c> is any text but <c>/</c>, <c>**</c> any text, <c>?</c> one character.</summary>
    internal static Regex Glob(string pattern)
    {
        var text = new StringBuilder("^");
        for (var i = 0; i < pattern.Length; i++)
        {
            switch (pattern[i])
            {
                case '*' when i + 1 < pattern.Length && pattern[i + 1] == '*':
                    if (i + 2 < pattern.Length && pattern[i + 2] == '/')
                    {
                        text.Append("(?:.*/)?");
                        i += 2;
                    }
                    else
                    {
                        text.Append(".*");
                        i++;
                    }

                    break;
                case '*':
                    text.Append("[^/]*");
                    break;
                case '?':
                    text.Append("[^/]");
                    break;
                default:
                    text.Append(Regex.Escape(pattern[i].ToString()));
                    break;
            }
        }

        return new Regex(text.Append('$').ToString(), RegexOptions.CultureInvariant);
    }

    /// <summary>Whether a glob matches the file a definition is in, its name or its qualified name.</summary>
    private static bool Matches(Regex pattern, TypeDef definition) =>
        pattern.IsMatch(definition.Name) || pattern.IsMatch(definition.QualifiedName) || (definition.Source != null && pattern.IsMatch(definition.Source.File));

    private Placement Layouts(DocDocument document, Directive node)
    {
        var result = new List<TypeDef>();
        var read = new DirectiveOptions(node, document.Errors);
        read.Allow(DirectiveOptions.Display);
        var options = read.Layout(_options.Layout, LayoutBlock.Table);
        if (node.Args.Count == 0) read.Error("fs:layout needs the name of a definition: <!-- fs:layout Name -->");
        foreach (var name in node.Args)
        {
            var lookup = _project.Resolve(name);
            if (lookup.Definition == null) read.Error(lookup.Error ?? $"Unknown type '{name}'");
            else result.Add(lookup.Definition);
        }

        // A name in hide that no named definition has as a field is a typo, which would leave the field in the table without a word.
        var known = result.SelectMany(FieldNames).ToHashSet(StringComparer.Ordinal);
        var checkable = !read.Failed;
        foreach (var hidden in options.Hide.Where(h => checkable && !known.Contains(h)).Distinct(StringComparer.Ordinal).ToList())
            read.Error($"The option 'hide' names '{hidden}', which is no field of {(result.Count == 1 ? result[0].QualifiedName : "the definitions of this directive")}");
        return new Placement(read.Failed ? [] : result, options, false);
    }

    /// <summary>The names of the rows <c>hide</c> can leave out of the table of a definition: its fields, and those of the structs its cases hold.</summary>
    private IEnumerable<string> FieldNames(TypeDef definition) => definition switch
    {
        StructDef s => s.Fields.Select(f => f.Name),
        VariantDef v => v.Cases.Select(c => DocText.PayloadStruct(c.Type, _project))
            .OfType<StructDef>().SelectMany(s => s.Fields.Select(f => f.Name)),
        _ => [],
    };

    private Regex[]? Skip(DocDocument document, Directive node)
    {
        if (node.Options.Count > 0) document.Errors.Error("fs:skip takes names and globs, no options", node.Where);
        else if (node.Args.Count == 0) document.Errors.Error("fs:skip needs names or globs: <!-- fs:skip Name Other* -->", node.Where);
        else return node.Args.Select(Glob).ToArray();
        return null;
    }

    private Placement? Remaining(DocDocument document, Directive node, HashSet<TypeDef> taken, HashSet<TypeDef> skipped)
    {
        var read = new DirectiveOptions(node, document.Errors);
        read.Allow(DirectiveOptions.Display, DirectiveOptions.Selection, ["group"]);
        if (node.Args.Count > 0) read.Error("fs:remaining takes options only");
        var options = read.Layout(_options.Layout, LayoutBlock.Entry);
        var grouped = read.Choice("group", "none", "kind") == 1;
        if (grouped && options.Level < 2) read.Error("group=kind needs a level of at least 2 for the headings of the groups");
        var selection = Select(read);
        if (read.Failed) return null;
        return new Placement(selection.Where(d => !taken.Contains(d) && !skipped.Contains(d)).ToList(), options, grouped);
    }

    /// <summary>The definitions a <c>kind</c>, <c>match</c>, <c>exclude</c>, <c>libraries</c> and <c>order</c> of a directive pick, in order.</summary>
    private List<TypeDef> Select(DirectiveOptions read)
    {
        var kinds = read.KindList();
        var match = read.List("match")?.Select(Glob).ToList();
        var exclude = read.List("exclude")?.Select(Glob).ToList();
        var order = read.Choice("order", "name", "source") switch { 0 => DocOrder.Name, 1 => DocOrder.Source, _ => _options.Order };
        return Universe(read.Bool("libraries") ?? false)
            .Where(d => kinds == null || kinds.Contains(KindOf(d)))
            .Where(d => match == null || match.Any(p => Matches(p, d)))
            .Where(d => exclude == null || !exclude.Any(p => Matches(p, d)))
            .OrderBy(d => d, Comparer(order))
            .ToList();
    }

    // ------------------------------------------------------------------ rendering

    private sealed class DocLinks(DocComposer composer, DocDocument document) : ILinkResolver
    {
        public string? LinkTo(TypeDef definition)
        {
            var anchor = "#" + DocAnchors.Id(definition);
            if (document.PlacedSet.Contains(definition)) return anchor;
            if (!composer._firstDocument.TryGetValue(definition, out var index)) return null;
            return RelativeLink(document.Output, composer._documents[index].Output) + anchor;
        }
    }

    /// <summary>The path from one generated file to another, as a link: <c>../a/B.md</c>.</summary>
    internal static string RelativeLink(string from, string to)
    {
        var fromFolders = from.Split('/')[..^1];
        var toParts = to.Split('/');
        var common = 0;
        while (common < fromFolders.Length && common < toParts.Length - 1 && fromFolders[common] == toParts[common]) common++;
        var parts = Enumerable.Repeat("..", fromFolders.Length - common).Concat(toParts[common..]);
        // Every character that is not unreserved is percent encoded: a file name may hold '#', '%', '?', spaces and brackets.
        return string.Join("/", parts.Select(part => part == ".." ? part : Uri.EscapeDataString(part)));
    }

    private void Render(DocDocument document)
    {
        var links = new DocLinks(this, document);
        var anchored = new HashSet<TypeDef>(ReferenceEqualityComparer.Instance);
        var lines = new List<string>();
        var pending = false;
        var swallow = false;

        void Line(string text)
        {
            // A directive that made nothing, between two empty lines, takes one of them with it.
            var blank = text.Trim().Length == 0;
            var drop = swallow && blank;
            swallow = false;
            if (drop) return;
            if (pending && !blank) lines.Add("");
            pending = false;
            lines.Add(text);
        }

        void Block(string text)
        {
            if (text.Length == 0)
            {
                swallow = lines.Count == 0 || lines[^1].Trim().Length == 0;
                return;
            }

            swallow = false;
            if (lines.Count > 0 && lines[^1].Trim().Length > 0) lines.Add("");
            lines.AddRange(text.Split('\n'));
            pending = true;
        }

        string Entries(Directive node, IEnumerable<TypeDef> definitions, LayoutOptions options)
        {
            var blocks = new List<string>();
            foreach (var definition in definitions)
            {
                try
                {
                    blocks.Add(_markdown.Render(definition, options with { Anchor = anchored.Add(definition) }, links));
                }
                catch (FormatDefinitionException e)
                {
                    document.Errors.Error($"{definition.QualifiedName}: {e.Message}", node.Where);
                }
            }

            return string.Join("\n\n", blocks);
        }

        foreach (var node in document.Nodes)
        {
            switch (node)
            {
                case ProseLine prose:
                    Line(prose.InFence ? prose.Text : References(prose, document));
                    break;
                case Directive { Name: "layout" } layout:
                    Block(document.Taken.TryGetValue(layout, out var named) && named.Definitions.Count > 0 ? Entries(layout, named.Definitions, named.Options) : "");
                    break;
                case Directive { Name: "remaining" } remaining:
                    Block(document.Taken.TryGetValue(remaining, out var found) && found.Definitions.Count > 0 ? RemainingBlock(remaining, found, Entries) : "");
                    break;
                case Directive { Name: "index" } index:
                    Block(Index(index, document, links));
                    break;
                case Directive { Name: "conventions" } conventions:
                    if (conventions.Args.Count > 0 || conventions.Options.Count > 0) document.Errors.Error("fs:conventions takes no arguments", conventions.Where);
                    else Block(Conventions());
                    break;
                case Directive { Name: "skip" }:
                    Block("");
                    break;
                case Directive unknown:
                    if (!Directives.Contains(unknown.Name))
                        document.Errors.Error($"Unknown directive fs:{unknown.Name} ({string.Join(", ", Directives)})", unknown.Where);
                    break;
            }
        }

        if (document.Errors.HasErrors) return;
        while (lines.Count > 0 && lines[^1].Trim().Length == 0) lines.RemoveAt(lines.Count - 1);
        while (lines.Count > 0 && lines[0].Trim().Length == 0) lines.RemoveAt(0);
        document.Content = MarkerLine(document) + "\n" + (lines.Count == 0 ? "" : "\n" + string.Join("\n", lines) + "\n");
    }

    private static string MarkerLine(DocDocument document) => document.Template == null
        ? $"{Marker} without a template. Add templates (docs/*.fsdoc.md) to write your own. -->"
        : $"{Marker} from {document.Template}. Edit that file, not this one. -->";

    private static string RemainingBlock(Directive node, Placement placement, Func<Directive, IEnumerable<TypeDef>, LayoutOptions, string> entries)
    {
        if (!placement.Grouped) return entries(node, placement.Definitions, placement.Options);

        // The heading of a group is one level above its entries; the shift of the node is part of the level already.
        var heading = new string('#', Math.Clamp(placement.Options.Level - 1, 1, 6));
        var blocks = new List<string>();
        foreach (var (kind, title) in new[] { ("packet", "Packets"), ("struct", "Structs"), ("variant", "Variants"), ("enum", "Enums"), ("bitfield", "Bit fields"), ("alias", "Aliases") })
        {
            var members = placement.Definitions.Where(d => KindOf(d) == kind).ToList();
            if (members.Count > 0) blocks.Add($"{heading} {title}\n\n{entries(node, members, placement.Options)}");
        }

        return string.Join("\n\n", blocks);
    }

    // ------------------------------------------------------------------ index and conventions

    private string Index(Directive node, DocDocument document, ILinkResolver links)
    {
        var read = new DirectiveOptions(node, document.Errors);
        read.Allow(["kind", "match", "exclude", "scope", "order", "names"]);
        if (node.Args.Count > 0) read.Error("fs:index takes options only");
        var scope = read.Choice("scope", "all", "document");
        var titles = read.Choice("names", "name", "title") switch { 1 => true, 0 => false, _ => _options.Layout.Names == NameStyle.Title };
        var kinds = read.KindList();
        var match = read.List("match")?.Select(Glob).ToList();
        var exclude = read.List("exclude")?.Select(Glob).ToList();
        var order = read.Choice("order", "name", "source") switch { 0 => DocOrder.Name, 1 => DocOrder.Source, _ => _options.Order };
        if (read.Failed) return "";

        IEnumerable<TypeDef> definitions = scope == 1 ? document.PlacedList : _documents.Where(d => !d.Errors.HasErrors).SelectMany(d => d.PlacedList).Distinct();
        return string.Join("\n", definitions
            .Where(d => kinds == null || kinds.Contains(KindOf(d)))
            .Where(d => match == null || match.Any(p => Matches(p, d)))
            .Where(d => exclude == null || !exclude.Any(p => Matches(p, d)))
            .OrderBy(d => d, Comparer(order))
            .Select(d =>
            {
                var name = titles && !string.IsNullOrWhiteSpace(d.Title) ? MarkdownEscape.Heading(d.Title) : MarkdownEscape.CodeSpan(d.Name, false);
                var line = $"- [{name}]({links.LinkTo(d)})";
                return Summary(string.IsNullOrWhiteSpace(d.Doc) && !titles ? d.Title : d.Doc) is { Length: > 0 } summary ? $"{line} - {summary}" : line;
            }));
    }

    /// <summary>
    /// The first sentence of the first paragraph of a description, on one line. A full stop inside a code span or a link
    /// (<c>`a. b`</c>, <c>[a. b](x.y. z)</c>) does not end it, so the summary never has an unclosed span.
    /// </summary>
    internal static string Summary(string? doc)
    {
        var paragraph = MarkdownEscape.Normalize(doc).Split("\n\n")[0];
        var text = Regex.Replace(paragraph, @"\s+", " ").Trim();
        for (var i = 0; i < text.Length;)
        {
            var c = text[i];
            if (c == '\\')
            {
                i += 2;
            }
            else if (c == '`')
            {
                i = SkipCodeSpan(text, i);
            }
            else if (c == '[')
            {
                i = SkipLink(text, i);
            }
            else if (c is '.' or '!' or '?' && (i + 1 == text.Length || text[i + 1] == ' ') && !IsAbbreviation(text, i))
            {
                return text[..(i + 1)];
            }
            else
            {
                i++;
            }
        }

        return text;
    }

    /// <summary>The index after the code span that starts at <paramref name="start"/>; a run of backticks that is never closed is text.</summary>
    private static int SkipCodeSpan(string text, int start)
    {
        var run = 1;
        while (start + run < text.Length && text[start + run] == '`') run++;
        var from = start + run;
        while (from < text.Length)
        {
            var close = text.IndexOf('`', from);
            if (close < 0) break;
            var length = 1;
            while (close + length < text.Length && text[close + length] == '`') length++;
            if (length == run) return close + length;
            from = close + length;
        }

        return start + run;
    }

    /// <summary>The index after the link or image that starts at <paramref name="start"/> (<c>[text](target)</c>); a bracket that is no link is text.</summary>
    private static int SkipLink(string text, int start)
    {
        var depth = 0;
        for (var i = start; i < text.Length;)
        {
            switch (text[i])
            {
                case '\\':
                    i += 2;
                    continue;
                case '`':
                    i = SkipCodeSpan(text, i);
                    continue;
                case '[':
                    depth++;
                    break;
                case ']':
                    depth--;
                    break;
            }

            i++;
            if (depth != 0) continue;
            if (i >= text.Length || text[i] != '(') return start + 1;
            depth = 0;
            for (; i < text.Length; i++)
            {
                if (text[i] == '\\') i++;
                else if (text[i] == '(') depth++;
                else if (text[i] == ')' && --depth == 0) return i + 1;
            }

            return start + 1;
        }

        return start + 1;
    }

    /// <summary>Whether the full stop at <paramref name="index"/> ends <c>e.g.</c> or <c>i.e.</c> and so no sentence.</summary>
    private static bool IsAbbreviation(string text, int index) =>
        text[index] == '.' && index >= 3 && (text[(index - 3)..index] is "e.g" or "i.e") && (index == 3 || !char.IsLetterOrDigit(text[index - 4]));

    private string Conventions()
    {
        var defaults = _project.Defaults;
        var check = defaults.Check switch { PaddingCheck.Strict => "an error", PaddingCheck.Warn => "a warning", _ => "ignored" };
        return $"Numbers are {(defaults.Endian == Endian.Big ? "big" : "little")} endian unless a type says otherwise. " +
               $"Strings, bytes, arrays and maps that do not state a length start with their length, written as {MarkdownEscape.CodeSpan(DocTypeText.Plain(defaults.Length, _project), false)}, unless a type names its prefix. " +
               $"Strings are {DocText.EncodingText(defaults.String)} unless a type names an encoding. " +
               $"Padding that differs from what a writer writes is {check} unless a field names its check.";
    }

    // ------------------------------------------------------------------ references in prose

    /// <summary>A line of prose with its <c>[[size:X]]</c>, <c>[[offset:X.f]]</c> and <c>[[value:X.f]]</c> replaced (not in code spans; <c>\[[</c> is a literal <c>[[</c>).</summary>
    private string References(ProseLine line, DocDocument document)
    {
        var text = line.Text;
        if (!text.Contains("[[", StringComparison.Ordinal)) return text;
        var result = new StringBuilder();
        for (var i = 0; i < text.Length;)
        {
            var c = text[i];
            if (c == '`')
            {
                var run = 1;
                while (i + run < text.Length && text[i + run] == '`') run++;
                var close = text.IndexOf(new string('`', run), i + run, StringComparison.Ordinal);
                while (close >= 0 && close + run < text.Length && text[close + run] == '`') close = text.IndexOf(new string('`', run), close + run + 1, StringComparison.Ordinal);
                var end = close < 0 ? i + run : close + run;
                result.Append(text, i, end - i);
                i = end;
            }
            else if (c == '\\' && string.CompareOrdinal(text, i + 1, "[[", 0, 2) == 0)
            {
                result.Append("[[");
                i += 3;
            }
            else if (c == '[' && string.CompareOrdinal(text, i, "[[", 0, 2) == 0 && new[] { "size:", "offset:", "value:" }.Any(k => string.CompareOrdinal(text, i + 2, k, 0, k.Length) == 0))
            {
                var match = Reference.Match(text, i);
                var where = new SourceLocation(line.Where.File, line.Where.Line, i + 1);
                if (!match.Success)
                {
                    document.Errors.Error("Not a reference: write [[size:Name]], [[size:Name.field]], [[offset:Name.field]] or [[value:Name.field]] (\\[[ for the text)", where);
                    result.Append("[[");
                    i += 2;
                    continue;
                }

                try
                {
                    result.Append(Resolve(match.Groups[1].Value, match.Groups[2].Value));
                }
                catch (FormatDefinitionException e)
                {
                    document.Errors.Error($"[[{match.Groups[1].Value}:{match.Groups[2].Value}]]: {e.Message}", where);
                    result.Append(match.Value);
                }

                i += match.Length;
            }
            else
            {
                result.Append(c);
                i++;
            }
        }

        return result.ToString();
    }

    private string Resolve(string kind, string target)
    {
        var numberBase = _options.Layout.Base;
        if (kind == "size" && _project.Find(target) is { } whole)
        {
            var (size, unit) = SizeOfDefinition(whole);
            return Exact(size, unit, $"the size of {target}", numberBase);
        }

        var dot = target.LastIndexOf('.');
        if (dot < 0) throw new FormatDefinitionException(kind == "size" ? $"Unknown type '{target}'" : $"Write the field too: {target}.field");
        var lookup = _project.Resolve(target[..dot]);
        if (lookup.Definition == null) throw new FormatDefinitionException(lookup.Error ?? $"Unknown type '{target[..dot]}'");
        if (lookup.Definition is not StructDef structDef) throw new FormatDefinitionException($"{lookup.Definition.QualifiedName} is a {lookup.Definition.Kind}, not a struct: it has no fields");
        var name = target[(dot + 1)..];
        var layout = _markdown.Analyzer.Of(structDef);
        var field = structDef.Fields.FirstOrDefault(f => f.Name == name) ?? throw new FormatDefinitionException($"{structDef.QualifiedName} has no field '{name}'");

        if (kind == "value")
        {
            if (field.Const == null) throw new FormatDefinitionException($"{structDef.QualifiedName}.{name} has no const value");
            return DocText.ConstText(field, _project);
        }

        var row = layout.Rows.FirstOrDefault(r => r.Field == field) ?? throw new FormatDefinitionException($"{structDef.QualifiedName}.{name} has no row in the layout");
        if (kind == "size") return Exact(row.Size, layout.Unit, $"the size of {structDef.QualifiedName}.{name}", numberBase);
        if (row.Offset is { } offset) return LayoutNumbers.Format(offset, numberBase);
        var what = $"{structDef.QualifiedName}.{name}";
        throw new FormatDefinitionException(
            row.Virtual ? $"{what} is a virtual field: it is not stored, so it has no offset"
            : row.After != null ? $"The offset of {what} is not fixed: it depends on the value of an earlier field (it follows '{row.After}')"
            : $"The offset of {what} is not fixed: it follows a field that is conditional or that has no fixed size");
    }

    private (SizeRange Size, LayoutUnit Unit) SizeOfDefinition(TypeDef definition)
    {
        var analyzer = _markdown.Analyzer;
        return definition switch
        {
            StructDef s => (analyzer.Of(s).Total, analyzer.Of(s).Unit),
            VariantDef v => (analyzer.Of(v).Total, analyzer.Of(v).Unit),
            AliasDef a => (analyzer.Of(a).Size, analyzer.Of(a).Unit),
            EnumDef e => (analyzer.Of(e).Size, LayoutUnit.Bytes),
            BitfieldDef b => (analyzer.Of(b).Size, LayoutUnit.Bytes),
            _ => throw new FormatDefinitionException($"{definition.QualifiedName} has no size"),
        };
    }

    private static string Exact(SizeRange size, LayoutUnit unit, string what, NumberBase numberBase) =>
        size.IsExact ? LayoutNumbers.Format(size.Min, numberBase) : throw new FormatDefinitionException($"{what} is not fixed ({DocText.SizeText(size, unit, numberBase)})");
}
