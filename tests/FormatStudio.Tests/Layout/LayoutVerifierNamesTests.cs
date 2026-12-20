using FormatStudio.Model;
using FormatStudio.Testing;
using static FormatStudio.Tests.Layout.LayoutKit;

namespace FormatStudio.Tests.Layout;

/// <summary>What <see cref="LayoutVerifier.Check"/> does with the names it is asked about, with the iteration count, and with conditional padding.</summary>
public class LayoutVerifierNamesTests
{
    private const string Aligns = "struct: Aligns2\nfields:\n  - {name: a, type: u8}\n  - {name: b, type: varuint32}\n  - {name: p1, type: {align: 4}}\n  - {name: c, type: u16}\n  - {name: flag, type: bool}\n" +
                                  "  - {name: p2, type: {align: 8}, if: flag}\n  - {name: d, type: u8}\n";

    private const string Kind = "enum: Kind\ntype: u8\nvalues:\n  a: 0\n  b: 1\n";

    private const string Plain = "struct: Plain\nfields:\n  - {name: a, type: u8}\n";

    [Fact]
    public void AStructWithAConditionalAlignPasses()
    {
        var result = LayoutVerifier.Check(Project(Aligns), iterations: 300);
        Assert.Empty(result.Failures);
        Assert.Equal(1, result.Checked);
        Assert.Empty(result.Skipped);
    }

    [Fact]
    public void ConditionalPaddingAtTheStartAndAfterOtherRowsPasses()
    {
        var result = LayoutVerifier.Check(Project("struct: S\nfields:\n  - {name: flag, type: bool}\n  - {name: p0, type: {align: 4}, if: flag}\n  - {name: a, type: u8}\n  - {name: p1, type: {align: 8}, if: \"a > 100\"}\n  - {name: b, type: u32}\n"), iterations: 200);
        Assert.Empty(result.Failures);
        Assert.Equal(1, result.Checked);
    }

    [Theory]
    [InlineData("Nope", "Unknown type 'Nope'")]
    [InlineData("Kind", "Kind is an enum, not a struct")]
    public void ANameThatIsNoStructIsAnError(string name, string message)
    {
        var project = Project(Plain, Kind);
        Assert.Equal(message, Assert.Throws<FormatDefinitionException>(() => LayoutVerifier.Check(project, [name])).Message.Split(':')[0]);
        Assert.Throws<FormatDefinitionException>(() => LayoutVerifier.Check(project, ["Plain", name]));
    }

    [Fact]
    public void AnAliasNameIsNamedAsAnAlias()
    {
        var project = Project(Plain, "alias: Five\ntype: u40\n");
        Assert.Contains("Five is an alias, not a struct", Assert.Throws<FormatDefinitionException>(() => LayoutVerifier.Check(project, ["Five"])).Message);
    }

    [Fact]
    public void AStructCanBeNamedByItsName()
    {
        var result = LayoutVerifier.Check(Project(Plain, Kind), ["Plain"], iterations: 3);
        Assert.Equal(1, result.Checked);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    public void FewerThanOneIterationIsAnError(int iterations) =>
        Assert.Contains("at least 1", Assert.Throws<FormatDefinitionException>(() => LayoutVerifier.Check(Project(Plain), iterations: iterations)).Message);
}
