using System.Globalization;
using System.Text.Json.Nodes;
using FormatStudio.Model;
using FormatStudio.Projects;

namespace FormatStudio.Codegen.Memory;

/// <summary>What the memory generators share: which definitions they generate, and errors per definition.</summary>
internal abstract class MemoryEmitter(FormatProject project, IReadOnlySet<string> skipped)
{
    protected FormatProject Project { get; } = project;
    protected MemoryLayouts Layouts { get; } = new(project);
    protected GeneratedOutput Output { get; } = new();

    protected abstract string Generator { get; }

    public GeneratedOutput Run()
    {
        foreach (var definition in Project.Types.Values.OrderBy(d => d.Name, StringComparer.Ordinal))
        {
            if (definition is AliasDef || skipped.Contains(definition.QualifiedName)) continue;
            Try(definition, () =>
            {
                if (Project.Binding(definition, Generator) != null)
                    throw new CodegenException("Memory layouts don't support definitions bound to existing types");
                switch (definition)
                {
                    case StructDef structDef:
                        Struct(Layouts.Of(structDef));
                        break;
                    case EnumDef enumDef:
                        Enum(enumDef);
                        break;
                    default:
                        throw new CodegenException($"Memory layouts don't support {definition.Kind} definitions");
                }
            });
        }

        Finish();
        return Output;
    }

    protected void Try(TypeDef definition, Action generate)
    {
        try
        {
            generate();
        }
        catch (CodegenException e)
        {
            Output.Diagnostics.Error($"{definition.QualifiedName}: {e.Message}", definition.Source);
        }
    }

    protected abstract void Struct(MemoryStruct layout);

    protected abstract void Enum(EnumDef enumDef);

    protected virtual void Finish()
    {
    }

    /// <summary>The number of a <c>const</c> field's value: a number, a bool, or the name of an enum member (or of several flags).</summary>
    protected static decimal ConstNumber(FieldDef field, ScalarType type)
    {
        var value = field.Const!;
        if (value is JsonValue json)
        {
            if (json.TryGetValue<bool>(out var flag)) return flag ? 1 : 0;
            if (json.TryGetValue<string>(out var text) && type.Enum is { } enumDef)
            {
                long result = 0;
                foreach (var part in text.Split('|', StringSplitOptions.TrimEntries))
                {
                    var name = part.StartsWith(enumDef.Name + "::", StringComparison.Ordinal) ? part[(enumDef.Name.Length + 2)..] : part;
                    result |= (enumDef.FindByName(name) ?? throw new CodegenException($"{enumDef.Name} has no member {name}")).Value;
                }

                return result;
            }

            if (decimal.TryParse(json.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number)) return number;
        }

        throw new CodegenException($"The const of {field.Name} isn't a number");
    }

    /// <summary>Whether every member of an enum can be stored in a type.</summary>
    protected static void CheckMembersFit(EnumDef enumDef, PrimitiveKind kind)
    {
        if (!Primitives.IsInteger(kind)) throw new CodegenException($"{enumDef.Name} can only be stored as an integer, not as {Primitives.Name(kind)}");
        var (min, max) = Primitives.Range(kind);
        var unsigned = !Primitives.IsSigned(kind);
        foreach (var member in enumDef.Members)
        {
            decimal value = unsigned && Primitives.Bits(kind) == 64 ? unchecked((ulong)member.Value) : member.Value;
            if (value < min || value > max) throw new CodegenException($"{enumDef.Name}.{member.Name} ({value}) doesn't fit {Primitives.Name(kind)}");
        }
    }

    /// <summary>The 64 bits of an integer, for values above the signed range too.</summary>
    protected static long Bits(decimal value) => value > long.MaxValue ? unchecked((long)(ulong)value) : (long)value;
}
