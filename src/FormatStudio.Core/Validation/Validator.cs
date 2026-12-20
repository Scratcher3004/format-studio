using FormatStudio.Dsl;
using FormatStudio.Expressions;
using FormatStudio.Model;
using FormatStudio.Natives;
using FormatStudio.Projects;
using FormatStudio.Simulation;

namespace FormatStudio.Validation;

/// <summary>Checks references, expressions and tags of all definitions in a project.</summary>
public sealed class Validator
{
    private static readonly HashSet<string> ScopeNames = ["_parent", "_root"];

    private readonly FormatProject _project;
    private readonly DiagnosticBag _diagnostics;
    private readonly Domains _domains;

    /// <summary>What the definition being checked is made of (bits or bytes), and whether the type being checked is inside a bit region.</summary>
    private TypeDomain _host;
    private bool _inRegion;

    /// <summary>Where definitions with nothing on the wire were first used, and in which domain: they can't be used from both.</summary>
    private readonly Dictionary<TypeDef, (TypeDomain Domain, string Path)> _uses = [];

    private Validator(FormatProject project, DiagnosticBag diagnostics)
    {
        _project = project;
        _diagnostics = diagnostics;
        _domains = new Domains(project);
    }

    /// <summary>Validates the whole project and adds the findings to <see cref="FormatProject.Diagnostics"/>.</summary>
    public static void Validate(FormatProject project)
    {
        var validator = new Validator(project, project.Diagnostics);
        foreach (var definition in project.Types.Values.OrderBy(t => t.Name, StringComparer.Ordinal))
            validator.Check(definition);
        validator.CheckPacketIds();
        validator.CheckAliasCycles();
        validator.CheckNativeDefaults();
        validator.CheckBindings();
        validator.CheckLibrarySettings();
        validator.CheckTests();
    }

    /// <summary>Validates one definition against the project, e.g. while editing.</summary>
    public static DiagnosticBag Validate(FormatProject project, TypeDef definition)
    {
        var diagnostics = new DiagnosticBag();
        new Validator(project, diagnostics).Check(definition);
        return diagnostics;
    }

    private void Check(TypeDef definition)
    {
        if (_project.Natives.Find(definition.Name) != null)
            _diagnostics.Error($"{definition.Name} is the name of a native type, which references to it would mean; rename the definition", definition.Source);
        if (definition.Name == "bit")
            _diagnostics.Error("'bit' is a reserved name: the type of a single bit, which references to it mean; rename the definition", definition.Source);
        if (Primitives.TryParse(definition.Name, out _))
            _diagnostics.Warning($"{definition.Name} is the name of a primitive type, which references to it mean; rename the definition", definition.Source);
        if (definition.SkipCodegen is { All: false } skip)
        {
            foreach (var name in skip.Targets.Where(n => _project.Generators.Find(n) == null && _project.Settings.Codegen.All(t => t.Name != n)))
                _diagnostics.Warning($"{definition.Name}: skipCodegen names '{name}', which is neither a codegen target nor a generator", definition.Source);
        }

        _host = _domains.Of(definition) is var domain and (TypeDomain.Bit or TypeDomain.Byte) ? domain : TypeDomain.None;
        _inRegion = false;
        switch (definition)
        {
            case StructDef structDef:
                CheckStruct(structDef);
                break;
            case EnumDef enumDef:
                foreach (var duplicate in enumDef.Members.GroupBy(m => m.Value).Where(g => g.Count() > 1 && !enumDef.Flags))
                {
                    _diagnostics.Info($"Enum {enumDef.Name}: members {string.Join(", ", duplicate.Select(m => m.Name))} share value {duplicate.Key}",
                        enumDef.Source);
                }

                var (min, max) = Primitives.Range(enumDef.Type.Kind);
                foreach (var member in enumDef.Members.Where(m => m.Value < min || m.Value > max))
                    _diagnostics.Error($"Enum {enumDef.Name}: {member.Name} = {member.Value} doesn't fit {enumDef.Type}", enumDef.Source);
                break;
            case VariantDef variant:
                CheckVariant(variant);
                break;
            case AliasDef alias:
                CheckType(alias.Target, alias.Source, $"{alias.Name}", null);
                break;
            case BitfieldDef bitfield:
                foreach (var member in bitfield.Members.Where(m => m.Type != null && m.Type != "bool"))
                {
                    if (_project.Find(member.Type!) is not EnumDef)
                        _diagnostics.Error($"Bitfield {bitfield.Name}.{member.Name}: '{member.Type}' is not bool or an enum", bitfield.Source);
                }

                foreach (var duplicate in bitfield.Members.GroupBy(m => m.Name).Where(g => g.Count() > 1))
                    _diagnostics.Error($"Bitfield {bitfield.Name}: duplicate member '{duplicate.Key}'", bitfield.Source);
                break;
        }
    }

    /// <summary>The project's bindings name definitions it has, and no definition is bound twice for a generator.</summary>
    private void CheckBindings()
    {
        var bound = new Dictionary<(TypeDef, string), Codegen.TypeBinding>();
        foreach (var binding in _project.Bindings)
        {
            var lookup = _project.Resolve(binding.Definition);
            if (lookup.Definition is not { } definition)
            {
                _diagnostics.Error($"Binding of {binding.Definition}: {lookup.Error}", binding.Source);
                continue;
            }

            foreach (var generator in binding.Codegen.Keys)
            {
                var other = bound.GetValueOrDefault((definition, generator))
                            ?? _project.Modules.Values.SelectMany(m => m.Bindings)
                                .FirstOrDefault(b => b.Codegen.ContainsKey(generator) && ReferenceEquals(_project.Find(b.Definition), definition));
                if (other != null) _diagnostics.Error($"{binding.Definition} is bound for {generator} in both {other.Source.File} and {binding.Source.File}", binding.Source);
                else bound[(definition, generator)] = binding;
            }
        }
    }

    /// <summary>
    /// Problems that make a test case fail whatever the definitions: its type, its hex or file, missing data, unknown keys,
    /// expectations it can't meet. A skipped case's type isn't checked, as it may be one the project doesn't have yet.
    /// </summary>
    private void CheckTests()
    {
        foreach (var test in _project.Tests)
        {
            var source = test.Source;
            var name = $"Test {test.Name}";
            foreach (var key in test.UnknownKeys)
            {
                var keys = key.Split('.')[0] switch
                {
                    "expect" when key.Contains('.') => TestExpectation.Keys,
                    "packet" when key.Contains('.') => PacketFrame.Keys,
                    "fuzz" when key.Contains('.') => FuzzOptions.Keys,
                    _ => TestFiles.Keys,
                };
                _diagnostics.Warning($"{name}: unknown key '{key}' ({string.Join(", ", keys)})", source);
            }

            if (test.Hex != null && test.File != null) _diagnostics.Error($"{name} has both a 'hex' and a 'file'; keep one", source);
            else if (test.Fuzz != null && (test.Value != null || test.HasBytes || test.Expect != null))
                _diagnostics.Error($"{name}: a fuzz case makes up its values, so it has no 'value', 'hex', 'file' or 'expect'", source);
            else if (test.Value == null && !test.HasBytes && test.Fuzz == null) _diagnostics.Error($"{name} needs a 'value', 'hex' or 'file'", source);
            if (test.Packet != null && test.Type == null && test.Value != null)
                _diagnostics.Error($"{name}: a packet case with a 'value' needs a 'type', the packet to encode it as", source);
            if (test.Expect is { ExpectsFailure: true } expect)
            {
                if (expect.Fails == ExpectedFailure.Encode && test.Value == null) _diagnostics.Error($"{name}: 'fails: encode' needs a 'value'", source);
                if (expect.Fails == ExpectedFailure.Decode && !test.HasBytes) _diagnostics.Error($"{name}: 'fails: decode' needs a 'hex' or 'file'", source);
                if (expect.HasValue || expect.Warnings != null || expect.Consumed != null)
                    _diagnostics.Warning($"{name}: a case that must fail only checks its error; 'value', 'warnings' and 'consumed' are ignored", source);
            }

            foreach (var target in test.SkipTargets.Keys.Where(t => _project.Settings.Codegen.All(c => c.Name != t) && _project.Generators.Find(t) == null))
                _diagnostics.Warning($"{name}: 'skip-targets' names '{target}', which is neither a codegen target nor a generator", source);
            if (test.HexAuto && test.Value == null)
                _diagnostics.Error($"{name}: 'hex: auto' is filled in from the value's encoding, so the case needs a 'value'", source);
            if (test.Hex != null && !test.HexAuto)
            {
                try
                {
                    Hex.Parse(test.Hex);
                }
                catch (System.FormatException e)
                {
                    _diagnostics.Error($"{name}: invalid hex: {e.Message}", source);
                }
            }

            if (test.File != null)
            {
                try
                {
                    if (!File.Exists(_project.TestFilePath(test))) _diagnostics.Error($"{name}: there is no file {test.File}", source);
                }
                catch (FormatDefinitionException e)
                {
                    _diagnostics.Error($"{name}: {e.Message}", source);
                }
            }

            if (test.Skip != null) continue;
            ProtocolDef? protocol = null;
            if (test.Packet?.Protocol is { } protocolName && (protocol = _project.FindProtocol(protocolName)) == null)
                _diagnostics.Error($"{name}: there is no protocol '{protocolName}'", source);
            if (test.Type == null) continue;
            TypeRef type;
            try
            {
                type = _project.Normalize(TypeExpressions.Parse(test.Type));
            }
            catch (System.FormatException e)
            {
                _diagnostics.Error($"{name}: {e.Message}", source);
                continue;
            }

            _arguments = (new HashSet<string>(), "");   // a case has no fields: the arguments of a struct with parameters are constants
            _host = TypeDomain.Byte;
            _inRegion = false;
            CheckType(type, source, test.Name, null);
            _arguments = null;
            if (_domains.Of(type) == TypeDomain.Bit)
                _diagnostics.Error($"{name}: {test.Type} is made of bits, which only exist inside a bits region; test a type that has one", source);
            if (test.Packet is not { } frame) continue;
            if (type is not NamedRef named || _project.Find(named.Name) is not StructDef { IsPacket: true } packet)
                _diagnostics.Error($"{name}: {test.Type} is not a packet, so its bytes can't start with a packet id", source);
            else if (protocol != null && !protocol.Contains(packet) || frame.Group != null && !packet.Groups.Contains(frame.Group))
                _diagnostics.Error($"{name}: {packet.Name} is not one of the packets the id is looked up among ({FrameText(frame)})", source);
        }

        foreach (var duplicate in _project.Tests.GroupBy(t => (t.Source?.File, t.Name)).Where(g => g.Count() > 1))
            _diagnostics.Warning($"Several tests are named {duplicate.Key.Name}", duplicate.Skip(1).First().Source);
    }

    private static string FrameText(PacketFrame frame) =>
        string.Join(", ", new[] { frame.Protocol is { } p ? "protocol " + p : null, frame.Group is { } g ? "group " + g : null }.OfType<string>());

    private void CheckStruct(StructDef structDef)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        CheckParams(structDef);
        foreach (var parameter in structDef.Params) names.Add(parameter.Name);
        var all = structDef.Fields.Select(f => f.Name).Concat(structDef.Params.Select(p => p.Name)).ToHashSet(StringComparer.Ordinal);
        _padding = structDef.Fields.Where(f => !f.HasValue).Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
        CheckWeight(structDef.Weight, structDef.Fields.Select(f => f.Name), structDef.Params.Select(p => p.Name), structDef.Source, structDef.Name);
        CheckMixed(structDef);
        for (var i = 0; i < structDef.Fields.Count; i++)
        {
            var field = structDef.Fields[i];
            var path = $"{structDef.Name}.{field.Name}";
            var source = field.Source ?? structDef.Source;
            if (!names.Add(field.Name)) _diagnostics.Error(structDef.Params.Any(p => p.Name == field.Name)
                ? $"The field '{field.Name}' has the name of a parameter" : $"Duplicate field '{field.Name}'", source, path);

            // Conditions and lengths are evaluated while reading, so they can only use earlier fields.
            CheckExpression(field.If, names, field.Name, source, path, "if");
            CheckExpression(field.Computed, all, null, source, path, "computed");
            CheckComputed(structDef, field, i, source, path);
            _arguments = (names, field.Name);
            if (field.Type is AlignRef align) CheckAlign(structDef, field, align, i, source, path);
            else CheckType(field.Type, source, path, names);
            _arguments = null;
            if (field.Const != null && field.If != null)
                _diagnostics.Warning("A conditional const field", source, path);
        }

        _padding = null;
    }

    /// <summary>A struct is either bit or byte: all its fields (virtual ones have no wire) are bits, or all are bytes.</summary>
    private void CheckMixed(StructDef structDef)
    {
        if (structDef.IsPacket && _domains.Of(structDef) == TypeDomain.Bit)
            _diagnostics.Error($"Packet {structDef.Name} is made of bits, which only exist inside a bits region; a packet is bytes", structDef.Source, structDef.Name);
        var fields = structDef.Fields.Where(f => !f.Virtual).Select(f => (f.Name, Domain: _domains.Of(f.Type)))
            .Where(f => f.Domain is TypeDomain.Bit or TypeDomain.Byte).ToList();
        if (fields.Count == 0 || fields.All(f => f.Domain == fields[0].Domain)) return;
        var other = fields.First(f => f.Domain != fields[0].Domain);
        _diagnostics.Error($"Field '{fields[0].Name}' is a {Domains.Name(fields[0].Domain)} type but '{other.Name}' is a {Domains.Name(other.Domain)} type; a struct is either bit or byte",
            structDef.Source, structDef.Name);
    }

    /// <summary>A variant is either bit or byte: its tag and its cases.</summary>
    private void CheckMixed(VariantDef variant)
    {
        var parts = (variant.Tag is { } tag ? [("the tag", _domains.Of(tag))] : Enumerable.Empty<(string, TypeDomain)>())
            .Concat(variant.Cases.Where(c => c.Type != null).Select(c => ($"case '{c.Name}'", _domains.Of(c.Type!))))
            .Where(p => p.Item2 is TypeDomain.Bit or TypeDomain.Byte).ToList();
        if (parts.Count == 0 || parts.All(p => p.Item2 == parts[0].Item2)) return;
        var other = parts.First(p => p.Item2 != parts[0].Item2);
        _diagnostics.Error($"Variant {variant.Name}: {parts[0].Item1} is a {Domains.Name(parts[0].Item2)} type but {other.Item1} is a {Domains.Name(other.Item2)} type; a variant is either bit or byte",
            variant.Source, variant.Name);
    }

    /// <summary>
    /// <c>sizeof</c> and <c>crc32</c> in the expression of a computed field: their arguments are fields of the struct that
    /// have a value; the field itself can only be counted by <c>sizeof</c>, and only with a fixed size. A <c>crc32</c> field is
    /// an integer that holds 32 unsigned bits. A computed field they name must come before this field, as later ones aren't
    /// calculated yet. And <c>verify</c> needs the expression to compare with.
    /// </summary>
    private void CheckComputed(StructDef structDef, FieldDef field, int index, SourceLocation? source, string path)
    {
        if (field.Verify == PaddingCheck.Ignore) _diagnostics.Error("verify is warn or strict", source, path);
        if (field.Verify != null && field.Computed == null) _diagnostics.Error("verify needs a computed field: it compares the value read with the calculated one", source, path);
        if (field.Virtual && field.Computed == null) _diagnostics.Error("virtual needs a computed field: a virtual field is not on the wire, it only holds the calculated value", source, path);
        if (field.Computed == null || !Expr.TryParse(field.Computed, out var expression, out _)) return;
        foreach (var call in expression!.Calls().Where(c => ExprFunctions.TakesFields(c.Function)))
        {
            foreach (var argument in call.Arguments)
            {
                if (argument is not NameExpr name)
                {
                    _diagnostics.Error($"{call.Function}() takes the names of fields, not '{argument}'", source, path);
                }
                else if (structDef.Params.Any(p => p.Name == name.Name))
                {
                    _diagnostics.Error($"{call.Function}() names '{name.Name}', which is a parameter and not on the wire", source, path);
                }
                else if (structDef.Fields.FirstOrDefault(f => f.Name == name.Name) is { } named && _domains.Of(named.Type) == TypeDomain.Bit)
                {
                    _diagnostics.Error($"{call.Function}() counts whole bytes, but '{name.Name}' is made of bits", source, path);
                }
                else if (name.Name == field.Name)
                {
                    if (call.Function == "crc32")
                        _diagnostics.Error($"crc32() can't include '{name.Name}', the field it is calculated for", source, path);
                    else if (_project.FixedWireSize(field.Type) == null)
                        _diagnostics.Error($"sizeof() includes '{name.Name}', the field it is calculated for, which has no fixed size (its size depends on its value)", source, path);
                }
                else if (structDef.Fields.FindIndex(f => f.Name == name.Name) is var position && position > index && structDef.Fields[position].Computed != null)
                {
                    _diagnostics.Error($"Computed field '{name.Name}' is used before it is calculated: {call.Function}() can only name computed fields that come before '{field.Name}'", source, path);
                }
            }
        }

        if (expression is CallExpr { Function: "crc32" } && !HoldsCrc(field.Type))
            _diagnostics.Error($"crc32() gives 0 to 4294967295, which doesn't fit {TypeExpressions.TryFormat(field.Type) ?? field.Type.ToString()}: use u32 or a wider integer", source, path);
    }

    /// <summary>Whether the type is an integer that holds 0 to 4294967295.</summary>
    private bool HoldsCrc(TypeRef type) => _project.Unalias(type) is PrimitiveRef primitive && Primitives.IsInteger(primitive.Kind)
        && Primitives.Range(primitive.Kind) is var (min, max) && min <= 0 && max >= uint.MaxValue;

    /// <summary>The names of the align fields of the struct being checked: they have no value, so expressions can't use them.</summary>
    private HashSet<string>? _padding;

    /// <summary>An align field: its range, its <c>from</c> field, and that it has no value of any kind.</summary>
    private void CheckAlign(StructDef structDef, FieldDef field, AlignRef align, int index, SourceLocation? source, string path)
    {
        if (align.To is < 2 or > 1048576) _diagnostics.Error($"align {align.To} is not in 2 to 1048576", source, path);
        if (align.Max < 0) _diagnostics.Error("The max of align can't be negative", source, path);
        if (align.From is { } from)
        {
            var target = structDef.Fields.Take(index).FirstOrDefault(f => f.Name == from);
            if (target == null) _diagnostics.Error($"align 'from' names '{from}', which is not an earlier field of {structDef.Name}", source, path);
            else if (!target.HasValue) _diagnostics.Error($"align 'from' names '{from}', which is an align field itself", source, path);
            else if (target.If != null) _diagnostics.Error($"align 'from' names '{from}', which is conditional and may not be there", source, path);
        }

        var keys = new[]
        {
            field.Const != null ? "const" : null, field.Computed != null ? "computed" : null, field.Default != null ? "default" : null,
            field.Min != null ? "min" : null, field.Max != null ? "max" : null, field.MinLength != null ? "minLength" : null,
            field.MaxLength != null ? "maxLength" : null, field.MinItems != null ? "minItems" : null, field.MaxItems != null ? "maxItems" : null,
            field.Pattern != null ? "pattern" : null,
        }.OfType<string>().ToList();
        if (keys.Count > 0) _diagnostics.Error($"An align field has no value, so {string.Join(", ", keys.Select(k => $"'{k}'"))} can't be used on it", source, path);
    }

    /// <summary>The fields (and parameters) before the field being checked, for the arguments of structs with parameters in its type.</summary>
    private (IReadOnlySet<string> Known, string Self)? _arguments;

    private void CheckParams(StructDef structDef)
    {
        if (structDef.Params.Count == 0) return;
        if (structDef.IsPacket) _diagnostics.Error($"Packet {structDef.Name} can't have parameters: nothing passes them to a packet", structDef.Source);
        foreach (var parameter in structDef.Params)
        {
            var path = $"{structDef.Name}.{parameter.Name}";
            var ok = parameter.Type switch
            {
                PrimitiveRef primitive => primitive.Kind == PrimitiveKind.Bool || Primitives.IsInteger(primitive.Kind),
                NamedRef { IsPlain: true } named => _project.Find(named.Name) is EnumDef,
                _ => false,
            };
            if (!ok) _diagnostics.Error($"Parameter {parameter.Name} is of {parameter.Type}; a parameter is a bool, an integer or an enum", structDef.Source, path);
        }
    }

    private void CheckExpression(string? text, IReadOnlySet<string> known, string? self, SourceLocation? source, string path,
        string what, string owner = "an earlier field")
    {
        if (text == null) return;
        if (!Expr.TryParse(text, out var expression, out var error))
        {
            _diagnostics.Error($"Invalid {what} expression: {error}", source, path);
            return;
        }

        foreach (var call in expression!.Calls())
        {
            var problem = ExprFunctions.Check(call.Function, call.Arguments.Count);
            if (problem == null && ExprFunctions.TakesFields(call.Function) && what != "computed")
                problem = $"{call.Function}() can only be used in the expression of a computed field";
            if (problem != null) _diagnostics.Error($"Invalid {what} expression: {problem}", source, path);
        }

        foreach (var name in expression.Names().Distinct())
        {
            if (_padding != null && _padding.Contains(name))
            {
                _diagnostics.Error($"The {what} expression uses '{name}', which is an align field and has no value", source, path);
                continue;
            }

            if (ScopeNames.Contains(name) || known.Contains(name) && name != self) continue;
            _diagnostics.Error($"The {what} expression uses '{name}', which is not {owner}", source, path);
        }

        foreach (var constant in Constants(expression))
        {
            if (_project.Find(constant.Enum) is not EnumDef enumDef || enumDef.FindByName(constant.Member) == null)
                _diagnostics.Error($"Unknown enum constant {constant}", source, path);
        }
    }

    private static IEnumerable<EnumConstExpr> Constants(Expr expression) => expression switch
    {
        EnumConstExpr constant => [constant],
        MemberExpr member => Constants(member.Target),
        IndexExpr index => Constants(index.Target).Concat(Constants(index.Index)),
        UnaryExpr unary => Constants(unary.Operand),
        BinaryExpr binary => Constants(binary.Left).Concat(Constants(binary.Right)),
        ConditionalExpr conditional => Constants(conditional.Condition).Concat(Constants(conditional.Then)).Concat(Constants(conditional.Else)),
        CallExpr call => call.Arguments.SelectMany(Constants),
        _ => [],
    };

    private void CheckArguments(NamedRef named, TypeDef target, SourceLocation? source, string path)
    {
        var parameters = (target as StructDef)?.Params ?? [];
        if (named.Arguments.Count == 0 && parameters.Count == 0) return;
        if (parameters.Count == 0)
        {
            _diagnostics.Error($"{target.Kind} {target.Name} has no parameters, but the reference gives arguments", source, path);
            return;
        }

        if (named.Arguments.Count != parameters.Count)
        {
            _diagnostics.Error($"Struct {target.Name} takes {parameters.Count} argument(s) ({string.Join(", ", parameters.Select(p => p.Name))}), not {named.Arguments.Count}",
                source, path);
            return;
        }

        if (_arguments is not var (known, self))
        {
            _diagnostics.Error($"Struct {target.Name} has parameters, so it can only be used in a struct field", source, path);
            return;
        }

        foreach (var argument in named.Arguments) CheckExpression(argument, known, self, source, path, "argument");
    }

    /// <param name="earlier">Fields usable in length and tag expressions, or null outside structs.</param>
    private void CheckType(TypeRef type, SourceLocation? source, string path, IReadOnlySet<string>? earlier)
    {
        switch (type)
        {
            case NamedRef named:
                var (target, error) = _project.Resolve(named.Name);
                if (target == null)
                {
                    _diagnostics.Error(error!, source, path);
                    return;
                }

                if (named.As != null)
                {
                    if (target is not EnumDef) _diagnostics.Error($"'as' only applies to enums, not to {target.Kind} {target.Name}", source, path);
                    else if (!Primitives.IsInteger(named.As.Kind)) _diagnostics.Error($"An enum can't be stored as {named.As}", source, path);
                }

                if (named.Tag != null)
                {
                    if (target is not VariantDef) _diagnostics.Error($"'tag' only applies to variants, not to {target.Kind} {target.Name}", source, path);
                    else if (earlier == null) _diagnostics.Error("An external variant tag can only be used in a struct field", source, path);
                    else CheckExpression(named.Tag, earlier, null, source, path, "tag");
                }
                else if (target is VariantDef { Tag: null })
                {
                    _diagnostics.Error($"Variant {target.Name} has no tag of its own; the use site needs 'tag'", source, path);
                }

                CheckArguments(named, target, source, path);
                CheckUse(target, source, path);
                break;
            case ArrayRef { Length.Kind: LengthKind.Until } array:
                CheckUntil(array, source, path);
                CheckByteLength(array, source, path);
                CheckType(array.Element, source, path + "[]", null);
                break;
            case ArrayRef { Length.Kind: LengthKind.Total } array:
                CheckTotal(array.Length, source, path);
                CheckTotalElement(array.Element, source, path);
                CheckType(array.Element, source, path + "[]", null);
                break;
            case ArrayRef array:
                CheckLength(array.Length, source, path, earlier, allowZero: false);
                CheckByteLength(array, source, path);
                CheckType(array.Element, source, path + "[]", null);
                break;
            case MapRef map:
                CheckLength(map.Length, source, path, earlier, allowZero: false);
                RequireRegion(map.Key, "a map", source, path);
                RequireRegion(map.Value, "a map", source, path);
                CheckType(map.Key, source, path + ".key", null);
                CheckType(map.Value, source, path + ".value", null);
                break;
            case StringRef str:
                CheckString(str, source, path, earlier);
                break;
            case BytesRef bytes:
                CheckLength(bytes.Length, source, path, earlier, allowZero: false);
                break;
            case SizedRef sized:
                CheckLength(sized.Length, source, path, earlier, allowZero: false);
                if (sized.Length.Kind == LengthKind.Eof) _diagnostics.Warning("A sized value with length eof is the same as the plain value", source, path);
                if (sized.Fill != null && sized.Length.Kind is not (LengthKind.Fixed or LengthKind.Expression))
                    _diagnostics.Error("'fill' needs a fixed length or a length expression", source, path);
                if (sized.Check != null && sized.Fill == null) _diagnostics.Error("'check' on a sized value needs 'fill'", source, path);
                if (sized.Fill != null && ReadsToEnd(sized.Inner))
                    _diagnostics.Warning("The value reads to the end of the region, so there is never any fill", source, path);
                RequireRegion(sized.Inner, "a sized value", source, path);
                CheckType(sized.Inner, source, path, earlier);
                break;
            case OptionalRef optional:
                RequireRegion(optional.Inner, "an optional", source, path);
                CheckType(optional.Inner, source, path, earlier);
                break;
            case BitIntRef bits:
                CheckBitInt(bits, source, path);
                break;
            case BitVarRef bitvar:
                if (bitvar.Group is < 1 or > 7) _diagnostics.Error($"bitvar {bitvar.Group} is not in 1 to 7 bits per group", source, path);
                if (bitvar.Max is < 1 or > 64) _diagnostics.Error($"The max of bitvar is {bitvar.Max}, which is not in 1 to 64", source, path);
                break;
            case BitRegionRef region:
                // The region inside is not checked on its own: it would report the nesting again.
                if (CheckRegion(region, source, path)) break;
                var outerRegion = _inRegion;
                _inRegion = true;
                CheckType(region.Inner, source, path, earlier);
                _inRegion = outerRegion;
                break;
            case AlignRef:
                _diagnostics.Error("align has no value, so it can only be the type of a struct field (not an element of an array or map, an optional, " +
                                   "the content of a sized value, an alias, a variant case, a parameter or a native type's argument)", source, path);
                break;
            case FixedPointRef fixedPoint when fixedPoint.FractionBits < 0 || fixedPoint.FractionBits >= Primitives.Bits(fixedPoint.Base.Kind):
                _diagnostics.Error($"Invalid number of fraction bits {fixedPoint.FractionBits}", source, path);
                break;
            case NativeRef native:
                BoundNative bound;
                try
                {
                    bound = _project.Bind(native);
                }
                catch (FormatDefinitionException e)
                {
                    _diagnostics.Error(e.Message, source, path);
                    break;
                }

                // Type arguments are read by the native type's code, outside the struct: they can't use its fields.
                for (var i = 0; i < bound.Args.Parameters.Count; i++)
                {
                    var parameter = bound.Args.Parameters[i];
                    if (parameter.Kind == NativeParameterKind.Type) CheckType(bound.Args.Type(parameter.Name), source, $"{path}<{parameter.Name}>", null);
                }

                break;
        }
    }

    /// <summary>A bit region holds bits only, and doesn't nest. Returns whether it has another region in it (reported once, here).</summary>
    private bool CheckRegion(BitRegionRef region, SourceLocation? source, string path)
    {
        if (_inRegion || _domains.HasRegion(region.Inner))
        {
            _diagnostics.Error("A bit region can't contain another bit region", source, path);
            return true;
        }

        if (_domains.Of(region.Inner) != TypeDomain.Byte) return false;
        _diagnostics.Error(_project.Unalias(region.Inner) is PrimitiveRef primitive
            ? $"{primitive} can't be used in a bit region; use uint, bit or bitvar"
            : $"{TypeExpressions.TryFormat(region.Inner) ?? region.Inner.ToString()} is made of bytes and can't be used in a bit region; use uint, bit or bitvar", source, path);
        return false;
    }

    /// <summary>Bits are only valid inside a bit region: the values of byte containers can't be bits.</summary>
    private void RequireRegion(TypeRef inner, string container, SourceLocation? source, string path)
    {
        if (_domains.Of(inner) == TypeDomain.Bit)
            _diagnostics.Error($"'{TypeExpressions.TryFormat(inner) ?? inner.ToString()}' is only valid inside a `bits` region, not as the value of {container}", source, path);
    }

    /// <summary>An array of bits has no byte length prefix and doesn't read to the end of the bytes.</summary>
    private void CheckByteLength(ArrayRef array, SourceLocation? source, string path)
    {
        if (array.Length.Kind is LengthKind.Default or LengthKind.Prefix or LengthKind.Eof or LengthKind.Zero or LengthKind.Until && _domains.Of(array.Element) == TypeDomain.Bit)
            _diagnostics.Error("arrays in a bit region need a fixed count, a length expression or total", source, path);
    }

    /// <summary>The elements of a total array are bits, structs or variants, and each has a weight to count by.</summary>
    private void CheckTotalElement(TypeRef element, SourceLocation? source, string path)
    {
        switch (_project.Unalias(element))
        {
            case BitRef or BitIntRef or BitVarRef:
                break;
            case NamedRef named when _project.Find(named.Name) is StructDef structDef:
                if (structDef.Weight == null)
                    _diagnostics.Error($"Element type {structDef.Name} has no weight; add 'weight:' to {structDef.Name} or its cases", source, path);
                break;
            case NamedRef named when _project.Find(named.Name) is VariantDef variant:
                if (variant.Cases.Any(c => c.Weight == null))
                {
                    _diagnostics.Error($"Element type {variant.Name} has no weight; add 'weight:' to {variant.Name} or its cases ({string.Join(", ", variant.Cases.Where(c => c.Weight == null).Select(c => c.Name))})",
                        source, path);
                }

                break;
            default:
                _diagnostics.Error("'total' needs struct, variant or bit elements", source, path);
                break;
        }
    }

    /// <summary>A definition with nothing on the wire fits bits and bytes, but one definition is read by one kind of reader.</summary>
    private void CheckUse(TypeDef target, SourceLocation? source, string path)
    {
        if (_domains.Of(target) != TypeDomain.None) return;
        var context = _inRegion ? TypeDomain.Bit : _host;
        if (context == TypeDomain.None) return;
        if (!_uses.TryGetValue(target, out var first))
            _uses[target] = (context, path);
        else if (first.Domain != context)
        {
            _diagnostics.Error($"{target.Kind} {target.Name} has nothing on the wire of its own, but is used in bits (at {(context == TypeDomain.Bit ? first.Path : path)}) " +
                               $"and in bytes (at {(context == TypeDomain.Bit ? path : first.Path)}); a definition is used from one of them", source, path);
        }
    }

    /// <summary>
    /// The width of a bit integer: a literal in range, or an expression over the parameters and earlier fields of the struct
    /// being checked (also in an array element, where lengths can't use them). Excess only goes with unsigned integers.
    /// </summary>
    private void CheckBitInt(BitIntRef bits, SourceLocation? source, string path)
    {
        var name = bits.Signed ? "int" : "uint";
        if (bits.Signed && bits.Excess != 0) _diagnostics.Error("A signed integer and 'excess' can't be used together: 'excess' needs 'uint'", source, path);
        if (bits.LiteralWidth is { } width)
        {
            var min = bits.Signed ? 1 : 0;
            if (width < min || width > 64) _diagnostics.Error($"{name} {width} is not in {min} to 64 bits", source, path);
        }
        else if (_arguments is var (known, self))
        {
            CheckExpression(bits.WidthExpr, known, self, source, path, "width");
        }
        else
        {
            _diagnostics.Error($"Width expression '{bits.WidthExpr}' can only be used in a struct field", source, path);
        }
    }

    /// <summary>
    /// The total of an array: a number or an expression over the parameters and earlier fields of the struct being checked (also
    /// inside a bit region, where lengths can't use them).
    /// </summary>
    private void CheckTotal(LengthSpec length, SourceLocation? source, string path)
    {
        if (string.IsNullOrWhiteSpace(length.Expression))
            _diagnostics.Error("'total' needs a number or an expression", source, path);
        else if (long.TryParse(length.Expression, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var total))
        {
            if (total < 0) _diagnostics.Error("The total of an array can't be negative", source, path);
        }
        else if (_arguments is var (known, self))
        {
            CheckExpression(length.Expression, known, self, source, path, "total");
        }
        else
        {
            _diagnostics.Error($"Total expression '{length.Expression}' can only be used in a struct field", source, path);
        }
    }

    /// <summary>
    /// The weight of a struct or a variant case is evaluated over the fields of the element: it can't use the parameters, which
    /// generated structs don't keep.
    /// </summary>
    private void CheckWeight(string? weight, IEnumerable<string> fields, IEnumerable<string> parameters, SourceLocation? source, string path)
    {
        if (weight == null) return;
        var known = fields.ToHashSet(StringComparer.Ordinal);
        var parameterNames = parameters.ToHashSet(StringComparer.Ordinal);
        if (Expr.TryParse(weight, out var expression, out _))
        {
            foreach (var name in expression!.Names().Distinct().Where(n => !known.Contains(n) && parameterNames.Contains(n)))
                _diagnostics.Error($"The weight expression uses '{name}', which is a parameter; a weight can only use the fields of the element", source, path);
        }

        CheckExpression(weight, known.Union(parameterNames).ToHashSet(StringComparer.Ordinal), null, source, path, "weight", "a field");
        if (Expr.TryParse(weight, out var parsed, out _) && AlwaysZero(parsed!))
            _diagnostics.Warning("weight is always 0; the list can't terminate", source, path);
    }

    private static bool AlwaysZero(Expr expression) => expression switch
    {
        LiteralExpr { Value: decimal number } => number == 0,
        ConditionalExpr conditional => AlwaysZero(conditional.Then) && AlwaysZero(conditional.Else),
        _ => false,
    };

    /// <summary>The names a case's weight can use: the fields of a struct payload, else <c>value</c> (or nothing without payload).</summary>
    private void CheckCaseWeight(VariantCase variantCase, SourceLocation? source, string path)
    {
        if (variantCase.Weight == null) return;
        if (variantCase.Type == null) CheckWeight(variantCase.Weight, [], [], source, path);
        else if (_project.Unalias(variantCase.Type) is NamedRef named && _project.Find(named.Name) is StructDef payload)
            CheckWeight(variantCase.Weight, payload.Fields.Select(f => f.Name), payload.Params.Select(p => p.Name), source, path);
        else CheckWeight(variantCase.Weight, ["value"], [], source, path);
    }

    /// <summary>Whether a value takes everything up to the end of its data (an <c>eof</c> length).</summary>
    private bool ReadsToEnd(TypeRef type) => _project.Unalias(type) switch
    {
        StringRef { Length.Kind: LengthKind.Eof } or BytesRef { Length.Kind: LengthKind.Eof } or ArrayRef { Length.Kind: LengthKind.Eof }
            or MapRef { Length.Kind: LengthKind.Eof } => true,
        _ => false,
    };

    /// <summary>The built-in generators, which write UTF-8, ASCII and Latin-1 strings.</summary>
    private static readonly string[] Utf8Generators = ["csharp", "csharp-stream", "java-stream", "c"];

    private void CheckString(StringRef str, SourceLocation? source, string path, IReadOnlySet<string>? earlier)
    {
        CheckLength(str.Length, source, path, earlier, allowZero: true);
        if (str.Padding != StringPadding.None && str.Length.Kind is not (LengthKind.Fixed or LengthKind.Expression))
            _diagnostics.Error("A padded string needs a fixed length or a length expression", source, path);
        if (str.Max < 0) _diagnostics.Error("A string's max can't be negative", source, path);
        if (str.Check != null && str.Padding == StringPadding.None)
            _diagnostics.Error("'check' only applies to padded strings (pad: zero, a character or terminated)", source, path);
        var encoding = str.Encoding ?? _project.Defaults.String;
        if (Strings.UnitSize(encoding) == 2 && str.Length.Kind == LengthKind.Fixed && str.Length.Fixed % 2 != 0)
            _diagnostics.Error($"A {TypeExpressions.EncodingName(encoding)} string needs an even number of bytes, not {str.Length.Fixed}", source, path);

        // Generators fail on these only when they run: say so while editing.
        var targets = _project.Settings.Codegen.Where(t => Utf8Generators.Contains(t.Generator)).Select(t => t.Name).ToList();
        if (targets.Count == 0) return;
        if (encoding is not (StringEncoding.Utf8 or StringEncoding.Ascii or StringEncoding.Latin1))
            _diagnostics.Warning($"Code generation ({string.Join(", ", targets)}) supports UTF-8, ASCII and Latin-1 strings, not {TypeExpressions.EncodingName(encoding)}", source, path);
        else if (str.Padding == StringPadding.Padded && str.Pad > (encoding == StringEncoding.Latin1 ? 0xFF : 0x7F))
            _diagnostics.Warning($"Code generation ({string.Join(", ", targets)}) only supports pad characters of one byte", source, path);
    }

    private void CheckLength(LengthSpec length, SourceLocation? source, string path, IReadOnlySet<string>? earlier, bool allowZero)
    {
        switch (length.Kind)
        {
            case LengthKind.Zero when !allowZero:
                _diagnostics.Error("Zero-terminated length only applies to strings", source, path);
                break;
            case LengthKind.Expression when earlier == null:
                _diagnostics.Error($"Length expression '{length.Expression}' can only be used in a struct field", source, path);
                break;
            case LengthKind.Expression:
                CheckExpression(length.Expression, earlier!, null, source, path, "length");
                break;
            case LengthKind.Fixed when length.Fixed < 0:
                _diagnostics.Error("A fixed length can't be negative", source, path);
                break;
            case LengthKind.Until:
                _diagnostics.Error("'until' only applies to arrays", source, path);
                break;
            case LengthKind.Total:
                _diagnostics.Error("'total' only applies to arrays", source, path);
                break;
        }
    }

    /// <summary>The end condition of an array is evaluated over the fields of each element, which must be a struct.</summary>
    private void CheckUntil(ArrayRef array, SourceLocation? source, string path)
    {
        if (_project.Unalias(array.Element) is not NamedRef element || _project.Find(element.Name) is not StructDef structDef)
        {
            _diagnostics.Error("An array with 'until' needs struct elements, whose fields the condition uses", source, path);
            return;
        }

        // The names are those of the element's fields, not of the struct being checked.
        var outer = _padding;
        _padding = structDef.Fields.Where(f => !f.HasValue).Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
        try
        {
            CheckExpression(array.Length.Expression, structDef.Fields.Select(f => f.Name).ToHashSet(StringComparer.Ordinal), null, source, path, "until");
        }
        finally
        {
            _padding = outer;
        }
    }

    private void CheckVariant(VariantDef variant)
    {
        var kind = _project.TagKind(variant);
        var tagEnum = variant.Tag is NamedRef tagRef ? _project.Find(tagRef.Name) as EnumDef : null;
        var resolvedTag = variant.Tag != null && kind != VariantTagKind.Enum ? _project.Unalias(variant.Tag) : null;
        if (variant.Tag is NamedRef named && tagEnum == null && resolvedTag is not (StringRef or PrimitiveRef))
            _diagnostics.Error($"Variant {variant.Name}: the tag '{named.Name}' must be an enum, an integer or a string", variant.Source);
        else if (resolvedTag is BitIntRef bitTag && (bitTag.Signed || bitTag.Excess != 0 || bitTag.LiteralWidth is not (> 0 and <= 64)))
            _diagnostics.Error($"Variant {variant.Name}: a bit tag is {{uint: n}}, n a constant from 1 to 64, without 'excess'", variant.Source);
        else if (resolvedTag is PrimitiveRef primitive && !Primitives.IsInteger(primitive.Kind))
            _diagnostics.Error($"Variant {variant.Name}: the tag must be an integer type", variant.Source);
        else if (resolvedTag is StringRef { Length.Kind: LengthKind.Eof or LengthKind.Expression })
            _diagnostics.Error($"Variant {variant.Name}: a string tag needs a length prefix, a fixed length or a terminator", variant.Source);

        CheckMixed(variant);
        var tags = new Dictionary<object, string>();
        foreach (var variantCase in variant.Cases)
        {
            var path = $"{variant.Name}.{variantCase.Name}";
            object? tag = variantCase.TagValue;
            switch (kind)
            {
                case VariantTagKind.String when variantCase.TagMember == null:
                    _diagnostics.Error($"Case {variantCase.Name} needs a string tag", variant.Source, path);
                    break;
                case VariantTagKind.String:
                    tag = variantCase.TagMember;
                    break;
                case VariantTagKind.Enum when variantCase.TagMember != null:
                    if (tagEnum!.FindByName(variantCase.TagMember) is { } member) tag = member.Value;
                    else _diagnostics.Error($"'{variantCase.TagMember}' is not a member of {tagEnum.Name}", variant.Source, path);
                    break;
                case VariantTagKind.Integer when variantCase.TagMember != null:
                    _diagnostics.Error($"Case tag '{variantCase.TagMember}' needs an enum or a string tag type", variant.Source, path);
                    break;
            }

            if (tag != null && !tags.TryAdd(tag, variantCase.Name))
                _diagnostics.Error($"Cases {tags[tag]} and {variantCase.Name} have the same tag {tag}", variant.Source, path);
            if (resolvedTag is BitIntRef { LiteralWidth: > 0 and < 63 } bitTag && variantCase.TagValue is { } tagValue && (tagValue < 0 || tagValue >= 1L << (int)bitTag.LiteralWidth))
                _diagnostics.Error($"Tag {tagValue} of case {variantCase.Name} doesn't fit uint {bitTag.LiteralWidth}", variant.Source, path);
            if (variantCase.Type != null) CheckType(variantCase.Type, variant.Source, path, null);
            CheckCaseWeight(variantCase, variant.Source, path);
        }

        if (resolvedTag is BitIntRef { LiteralWidth: > 0 and <= 8 } tagWidth && variant.Cases.All(c => c.TagValue != null))
        {
            var missing = Enumerable.Range(0, 1 << (int)tagWidth.LiteralWidth).Where(t => variant.Cases.All(c => c.TagValue != t)).ToList();
            if (missing.Count > 0)
            {
                _diagnostics.Info(missing.Count <= 6
                    ? $"Variant {variant.Name}: tag{(missing.Count == 1 ? "" : "s")} {string.Join(", ", missing.Take(missing.Count - 1))}{(missing.Count == 1 ? "" : " and ")}{missing[^1]} {(missing.Count == 1 ? "is not a case" : "are not cases")}; decoding {(missing.Count == 1 ? "it" : "them")} fails"
                    : $"Variant {variant.Name}: {missing.Count} of the {1 << (int)tagWidth.LiteralWidth} tags are not cases (from {missing[0]}); decoding them fails", variant.Source);
            }
        }
    }

    private void CheckPacketIds()
    {
        var protocols = _project.Settings.Protocols;
        if (protocols.Count == 0)
        {
            foreach (var group in _project.Packets.Where(p => p.HasId)
                         .GroupBy(p => (p.Id, p.TextId, string.Join(",", p.Groups.Order(StringComparer.Ordinal))))
                         .Where(g => g.Count() > 1))
            {
                _diagnostics.Error($"Packets {string.Join(", ", group.Select(p => p.Name))} share id {group.First().IdText}", group.First().Source);
            }

            CheckIdKinds(_project.Packets.ToList(), "The packets", null);
        }
        else
        {
            CheckProtocols();
        }

        foreach (var packet in _project.Packets.Where(p => !p.HasId))
            _diagnostics.Warning($"Packet {packet.Name} has no id", packet.Source);
    }

    /// <summary>A registry dispatches either integer or text ids: the packets it has can't mix them.</summary>
    private void CheckIdKinds(List<StructDef> packets, string what, ProtocolDef? protocol)
    {
        var text = packets.Where(p => p.TextId != null).ToList();
        if (text.Count == 0 || text.Count == packets.Count(p => p.HasId)) return;
        var message = $"{what} mix integer and text ids, which one registry can't dispatch: {string.Join(", ", text.Select(p => p.Name))} " +
                      $"{(text.Count == 1 ? "has a text id" : "have text ids")}";
        if (protocol == null) _diagnostics.Error(message, text[0].Source);
        else Protocol(Severity.Error, message, text[0].Source);
    }

    private void CheckProtocols()
    {
        var file = _project.FilePath is { } path ? new SourceLocation(_project.Relative(path)) : null;
        foreach (var duplicate in _project.Settings.Protocols.GroupBy(p => p.Name).Where(g => g.Count() > 1))
            Protocol(Severity.Error, $"Two protocols are named '{duplicate.Key}'", file);

        foreach (var protocol in _project.Settings.Protocols)
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(protocol.Name, "^[A-Za-z_][A-Za-z0-9_]*$"))
                Protocol(Severity.Error, $"Protocol name '{protocol.Name}' is not an identifier", file);
            else if (_project.Find(protocol.Name) != null)
                Protocol(Severity.Error, $"Protocol {protocol.Name} has the name of a definition", file);

            var packets = _project.PacketsOf(protocol).Where(p => p.HasId).ToList();
            if (packets.Count == 0)
                Protocol(Severity.Warning, $"Protocol {protocol.Name} has no packets (none is in all of the groups {string.Join(", ", protocol.Groups)})", file);
            foreach (var duplicate in packets.GroupBy(p => (p.Id, p.TextId)).Where(g => g.Count() > 1))
            {
                Protocol(Severity.Error, $"Packets {string.Join(", ", duplicate.Select(p => p.Name))} share id {duplicate.First().IdText} in protocol {protocol.Name}",
                    duplicate.First().Source);
            }

            CheckIdKinds(packets, $"The packets of protocol {protocol.Name}", protocol);
        }

        foreach (var packet in _project.Packets.Where(p => p.HasId && !_project.ProtocolsOf(p).Any()))
            Protocol(Severity.Warning, $"Packet {packet.Name} is in no protocol, so no registry dispatches it", packet.Source);
    }

    /// <summary>A finding that is fixed on the protocols (or in a packet's groups).</summary>
    private void Protocol(Severity severity, string message, SourceLocation? source) =>
        _diagnostics.Add(new Diagnostic(severity, message, source) { Area = Diagnostic.ProtocolsArea });

    private void CheckNativeDefaults()
    {
        var file = _project.FilePath is { } path ? new SourceLocation(_project.Relative(path)) : null;
        foreach (var (name, args) in _project.Defaults.Natives)
        {
            if (_project.Natives.Find(name) == null)
            {
                _diagnostics.Error($"Unknown default '{name}': not a setting ({string.Join(", ", FormatDefaults.Names)}) or a native type", file);
                continue;
            }

            try
            {
                _project.Bind(new NativeRef(name, args));
            }
            catch (FormatDefinitionException e)
            {
                _diagnostics.Error($"defaults.{name}: {e.Message}", file);
            }
        }
    }

    private void CheckLibrarySettings()
    {
        var settings = _project.Settings;
        var file = _project.FilePath is { } path ? new SourceLocation(_project.Relative(path)) : null;
        foreach (var dependency in settings.Dependencies)
        {
            if (!TypeExpressions.IsIdentifier(dependency.AliasOrName))
                _diagnostics.Error($"Library name or alias '{dependency.AliasOrName}' is not an identifier; give it one with 'as'", file);
        }

        foreach (var duplicate in settings.Dependencies.GroupBy(d => d.AliasOrName).Where(g => g.Count() > 1))
            _diagnostics.Error($"Two dependencies are called '{duplicate.Key}'; give one of them another name with 'as'", file);

        if (settings.Kind != ProjectKind.Library)
        {
            if (settings.Defaults.Inherit.Count > 0 || settings.Defaults.InheritAll)
                _diagnostics.Warning("defaults.inherit only applies to libraries (kind: library)", file);
            return;
        }

        foreach (var name in settings.Defaults.Inherit.Where(n => !FormatDefaults.Names.Contains(n) && _project.Natives.Find(n) == null))
            _diagnostics.Warning($"defaults.inherit: '{name}' is neither a setting ({string.Join(", ", FormatDefaults.Names)}) nor a native type", file);

        if (!TypeExpressions.IsIdentifier(settings.Name))
            _diagnostics.Error($"A library's name must be an identifier, as its definitions are referenced as {settings.Name}.Name", file);
        if (settings.Version == null) _diagnostics.Warning("A library needs a version to be packed", file);
        foreach (var packet in _project.Packets)
            _diagnostics.Error($"Libraries can't have packets yet; make {packet.Name} a struct", packet.Source);
        if (settings.Protocols.Count > 0) _diagnostics.Error("Libraries can't have protocols", file);
    }

    private void CheckAliasCycles()
    {
        foreach (var alias in _project.Types.Values.OfType<AliasDef>())
        {
            try
            {
                _project.Unalias(new NamedRef(alias.Name));
            }
            catch (FormatDefinitionException e)
            {
                _diagnostics.Error(e.Message, alias.Source);
            }
        }
    }
}
