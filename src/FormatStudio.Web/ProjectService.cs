using FormatStudio.Codegen;
using FormatStudio.Dsl;
using FormatStudio.Importers;
using FormatStudio.Model;
using FormatStudio.Natives;
using FormatStudio.Projects;
using FormatStudio.Simulation;
using FormatStudio.Testing;
using FormatStudio.Validation;

namespace FormatStudio.Web;

/// <summary>The project shown by the web UI. Reloaded from disk after every change.</summary>
public sealed class ProjectService
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, GeneratedOutput> _generated = new(StringComparer.Ordinal);
    private readonly Dictionary<TestCaseDef, CaseResult> _testResults = [];

    public ProjectService(string path, FileSandbox? sandbox = null, PluginPolicy? plugins = null)
    {
        Path = path;
        Sandbox = sandbox ?? FileSandbox.Unrestricted;
        Plugins = plugins ?? PluginPolicy.All;
        Reload();
    }

    public string Path { get; }
    /// <summary>The workspace; the project's files are only read and written inside it.</summary>
    public FileSandbox Sandbox { get; }
    /// <summary>Which plugins of native types are loaded; a rebuilt plugin is picked up by the next reload.</summary>
    public PluginPolicy Plugins { get; }
    public FormatProject? Project { get; private set; }
    public string? LoadError { get; private set; }
    /// <summary>Increased on every reload, so that pages can drop cached results.</summary>
    public int Version { get; private set; }

    public event Action? Changed;

    public void Reload()
    {
        lock (_lock)
        {
            try
            {
                Project = FormatProject.Load(Path, Sandbox, plugins: Plugins);
                LoadError = null;
            }
            catch (Exception e) when (e is FormatDefinitionException or IOException or System.FormatException or YamlDotNet.Core.YamlException)
            {
                LoadError = e.Message;
            }

            _generated.Clear();
            // The cases are read again, so their results are of the old ones.
            _testResults.Clear();
            Version++;
        }

        Changed?.Invoke();
    }

    /// <summary>The text of a definition's file, or the DSL of definitions without a file.</summary>
    public string Text(TypeDef definition)
    {
        // A library's definition as the project sees it: names qualified, defaults written out.
        if (definition.Owner != null) return DslWriter.Write(definition);
        var file = Sandbox.Check(Project!.FileFor(definition));
        return File.Exists(file) ? File.ReadAllText(file) : DslWriter.Write(definition);
    }

    public bool IsImported(TypeDef definition)
    {
        if (definition.Owner != null) return false;
        var file = Project!.FileFor(definition);
        return Sandbox.Contains(file) && ImporterRegistry.IsImported(file);
    }

    /// <summary>Parses and validates edited text against the rest of the project.</summary>
    public (TypeDef? Definition, DiagnosticBag Diagnostics) Check(string text, string fileName)
    {
        var diagnostics = new DiagnosticBag();
        var definition = DslReader.Read(text, fileName, diagnostics);
        if (definition != null && Project != null) diagnostics.AddRange(Validator.Validate(Project, definition));
        return (definition, diagnostics);
    }

    /// <summary>
    /// Decodes bytes as a definition that is still being edited, with the rest of the project as it is. A struct with
    /// parameters needs <paramref name="arguments"/> (constant expressions, one per parameter).
    /// </summary>
    public DecodeResult Preview(TypeDef draft, byte[] bytes, IReadOnlyList<string>? arguments = null) =>
        new Codec(Project!.With(draft)).Decode(new NamedRef(draft.Name, Args: arguments), bytes);

    /// <summary>Writes the text to the definition's file (or to <paramref name="file"/>) and reloads.</summary>
    public string Save(TypeDef original, string text, string? file = null)
    {
        file = Sandbox.Check(file ?? Project!.FileFor(original));
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
        Reload();
        return file;
    }

    /// <summary>Writes a test case (see <see cref="FormatProject.SaveTest"/>) and reloads.</summary>
    public string SaveTest(TestCaseDef test, string file, TestCaseDef? original)
    {
        var written = Project!.SaveTest(test, file, original);
        Reload();
        return written;
    }

    public void DeleteTest(TestCaseDef test)
    {
        Project!.DeleteTest(test);
        Reload();
    }

    /// <summary>Runs a test case against the simulator (see <see cref="TestRunner"/>).</summary>
    public CaseResult RunTest(TestCaseDef test) => TestRunner.Run(Project!, test);

    /// <summary>The last results of the project's cases (<see cref="RunTests"/>), until the project is reloaded.</summary>
    public IReadOnlyDictionary<TestCaseDef, CaseResult> TestResults => _testResults;

    /// <summary>Runs the cases (all of the project's by default) and keeps their results in <see cref="TestResults"/>.</summary>
    public IReadOnlyList<CaseResult> RunTests(IEnumerable<TestCaseDef>? tests = null)
    {
        var project = Project!;
        var codec = new Codec(project);
        var results = (tests ?? project.Tests).Select(t => TestRunner.Run(codec, t)).ToList();
        lock (_lock)
        {
            foreach (var result in results) _testResults[result.Case] = result;
        }

        Changed?.Invoke();
        return results;
    }

    /// <summary>A name for a new case in <paramref name="file"/>: <paramref name="name"/>, or with a number when it is taken.</summary>
    public string NewTestName(string file, string name)
    {
        var taken = Project!.Tests.Where(t => t.Source?.File == file).Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        if (!taken.Contains(name)) return name;
        var number = 2;
        while (taken.Contains($"{name}-{number}")) number++;
        return $"{name}-{number}";
    }

    /// <summary>Whether accepting what the case gives would make it pass (see <see cref="TestSnapshots.Accept"/>).</summary>
    public bool CanAccept(CaseResult result) => result.Failed && TestSnapshots.Accept(Project!, result).Update != null;

    /// <summary>Writes what the saved case gives into its file as what it expects, and reloads. Returns the keys written.</summary>
    public IReadOnlyList<string> AcceptTest(TestCaseDef test)
    {
        var (update, reason) = TestSnapshots.Accept(Project!, RunTest(test));
        if (update == null) throw new FormatDefinitionException($"Nothing to accept: {reason}");
        Project!.UpdateTest(test, update);
        Reload();
        return update.Keys;
    }

    /// <summary>Accepts what every failed case gives, as <c>test --update</c> does, and reloads.</summary>
    public IReadOnlyList<SnapshotOutcome> AcceptAll()
    {
        var outcomes = TestSnapshots.UpdateAll(Project!, () =>
        {
            Reload();
            return Project!;
        }, null, out _);
        Reload();
        return outcomes;
    }

    /// <summary>
    /// Where an override of an imported definition goes: the folder of the last source pattern
    /// (e.g. <c>overrides/**/*.yaml</c> gives <c>overrides/&lt;kind&gt;s/Name.yaml</c>), or null if there is none.
    /// </summary>
    public string? OverrideFile(TypeDef definition)
    {
        var pattern = Project!.Settings.Sources.LastOrDefault(s => !s.StartsWith('!'));
        if (pattern == null) return null;
        var wildcard = pattern.IndexOfAny(['*', '?', '[']);
        var folder = wildcard < 0 ? System.IO.Path.GetDirectoryName(pattern) ?? "" : pattern[..wildcard].TrimEnd('/');
        if (folder.Length == 0) return null;
        var overrideFolder = System.IO.Path.GetFullPath(System.IO.Path.Combine(Project.Directory, folder)) + System.IO.Path.DirectorySeparatorChar;
        if (System.IO.Path.GetFullPath(Project.FileFor(definition)).StartsWith(overrideFolder, StringComparison.Ordinal)) return null;
        var kindFolder = FormatProject.KindFolder(definition.Kind);
        return System.IO.Path.Combine(overrideFolder, kindFolder, definition.Name + ".yaml");
    }

    /// <summary>Definitions that use the given type: the project's own and those of its libraries.</summary>
    public IEnumerable<(TypeDef User, string Where)> References(TypeDef target)
    {
        if (Project == null) yield break;
        bool Uses(TypeRef type) => UsesType(type, name => Project.Find(name) == target);
        var definitions = Project.Types.Values.Concat(Project.Modules.Values.SelectMany(m => m.Types.Values));
        foreach (var definition in definitions.OrderBy(d => d.QualifiedName, StringComparer.Ordinal))
        {
            switch (definition)
            {
                case StructDef structDef:
                    foreach (var field in structDef.Fields.Where(f => Uses(f.Type))) yield return (definition, field.Name);
                    break;
                case VariantDef variant:
                    if (variant.Tag != null && Uses(variant.Tag)) yield return (definition, "tag");
                    foreach (var variantCase in variant.Cases.Where(c => c.Type != null && Uses(c.Type)))
                        yield return (definition, variantCase.Name);
                    break;
                case AliasDef alias when Uses(alias.Target):
                    yield return (definition, "type");
                    break;
                case BitfieldDef bitfield:
                    foreach (var member in bitfield.Members.Where(m => m.Type != null && Project.Find(m.Type) == target)) yield return (definition, member.Name);
                    break;
            }
        }
    }

    private static bool UsesType(TypeRef type, Func<string, bool> isTarget) => type switch
    {
        NamedRef named => isTarget(named.Name),
        ArrayRef array => UsesType(array.Element, isTarget),
        MapRef map => UsesType(map.Key, isTarget) || UsesType(map.Value, isTarget),
        OptionalRef optional => UsesType(optional.Inner, isTarget),
        SizedRef sized => UsesType(sized.Inner, isTarget),
        BitRegionRef region => UsesType(region.Inner, isTarget),
        NativeRef native => native.Types.Any(t => t != null && UsesType(t, isTarget)),
        _ => false,
    };

    /// <summary>The output of a codegen target, generated once per project version and target settings.</summary>
    public GeneratedOutput Generated(CodegenTarget target)
    {
        var key = target.Name + "\n" + target.Generator + "\n" + target.Options.ToJsonString();
        lock (_lock)
        {
            if (!_generated.TryGetValue(key, out var output)) _generated[key] = output = CodeGeneration.Generate(Project!, target);
            return output;
        }
    }

    /// <summary>
    /// Targets to show generated code with: the project's codegen targets, then the defaults of each generator that no
    /// target uses.
    /// </summary>
    public IReadOnlyList<CodegenTarget> PreviewTargets
    {
        get
        {
            var targets = Project?.Settings.Codegen ?? [];
            // Generators whose plugin isn't loaded have no defaults to show.
            var generators = (Project?.Generators ?? CodeGenerators.BuiltIn).All.Where(g => g is not DeclaredGenerator { Implementation: null });
            return targets.Concat(generators.Where(g => targets.All(t => t.Generator != g.Name)).Select(CodeGeneration.DefaultTarget)).ToList();
        }
    }

    /// <summary>Writes the protocols to the project file (see <see cref="FormatProject.SaveProtocols"/>) and reloads.</summary>
    public void SaveProtocols(IReadOnlyList<ProtocolDef> protocols)
    {
        Project!.SaveProtocols(protocols);
        Reload();
    }

    /// <summary>
    /// Writes the general settings to the project file (see <see cref="FormatProject.SaveSettings"/>) and reloads. When
    /// the project can't be loaded with them, the file is restored and the error thrown, so that the settings page stays
    /// usable.
    /// </summary>
    public void SaveSettings(ProjectSettings settings)
    {
        var file = Sandbox.Check(Project!.FilePath!);
        var previous = File.ReadAllText(file);
        Project.SaveSettings(settings);
        try
        {
            FormatProject.Load(Path, Sandbox, plugins: Plugins);
        }
        catch (Exception e) when (e is FormatDefinitionException or IOException or System.FormatException or YamlDotNet.Core.YamlException)
        {
            File.WriteAllText(file, previous);
            throw new FormatDefinitionException($"The project can't be loaded with these settings: {e.Message}");
        }

        Reload();
    }

    /// <summary>Writes the codegen targets to the project file (see <see cref="FormatProject.SaveCodegen"/>) and reloads.</summary>
    public void SaveCodegen(IReadOnlyList<CodegenTarget> targets)
    {
        Project!.SaveCodegen(targets);
        Reload();
    }
}
