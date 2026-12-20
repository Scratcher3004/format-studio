using FormatStudio.Model;
using FormatStudio.Projects;
using FormatStudio.Testing;
using static FormatStudio.Tests.Layout.LayoutKit;

namespace FormatStudio.Tests.Layout;

/// <summary>
/// The main correctness test of the layout analyzer: random values of every struct are encoded and decoded by the simulator, and the
/// spans of the decoded values must agree with the offsets and sizes of the layouts (see <see cref="LayoutVerifier"/>).
/// </summary>
public class LayoutSimulatorAgreementTests
{
    private static void AssertAgrees(string directory, int minimumChecked)
    {
        var project = FormatProject.Load(directory);
        var result = LayoutVerifier.Check(project, iterations: 30);
        Assert.True(result.Ok, $"{result.Failures.Count} layouts disagree with the simulator:\n" + string.Join("\n", result.Failures.Take(30)));
        Assert.True(result.Checked >= minimumChecked,
            $"Only {result.Checked} structs were checked, at least {minimumChecked} expected. Skipped:\n" + string.Join("\n", result.Skipped));
    }

    [Fact]
    public void TheJavaProtocolSampleAgrees() => AssertAgrees(TestPaths.JavaSample, 8);

    [Fact]
    public void TheDocumentationFixtureAgrees() => AssertAgrees(TestPaths.Docs, 14);

    [Fact]
    public void TheBitStreamFixtureAgrees() => AssertAgrees(TestPaths.BitStreams, 10);

    [Fact]
    public void AStructWithANativeTypeWithoutAPluginIsSkippedNotFailed()
    {
        var directory = TestPaths.NewTempDirectory();
        Directory.CreateDirectory(Path.Combine(directory, "types"));
        Directory.CreateDirectory(Path.Combine(directory, "generators"));
        File.WriteAllText(Path.Combine(directory, "p.fstudio.yaml"), "name: p\nsources: [types/*.yaml, generators/*.yaml]\n");
        File.WriteAllText(Path.Combine(directory, "generators", "rgb.yaml"), "native: rgb\nminSize: 3\n");
        File.WriteAllText(Path.Combine(directory, "types", "Plain.yaml"), "struct: Plain\nfields:\n  - {name: a, type: u8}\n");
        File.WriteAllText(Path.Combine(directory, "types", "Opaque.yaml"), "struct: Opaque\nfields:\n  - {name: a, type: rgb}\n");
        var project = FormatProject.Load(directory);
        Assert.DoesNotContain(project.Diagnostics, d => d.Severity == Severity.Error);
        var result = LayoutVerifier.Check(project, iterations: 5);
        Assert.True(result.Ok, string.Join("\n", result.Failures));
        Assert.Equal(1, result.Checked);
        Assert.Single(result.Skipped);
        Assert.StartsWith("Opaque: uses the native type rgb", result.Skipped[0]);
    }

    [Fact]
    public void StructsOfLibrariesAreCheckedToo()
    {
        var directory = TestPaths.NewTempDirectory();
        Directory.CreateDirectory(Path.Combine(directory, "types"));
        File.WriteAllText(Path.Combine(directory, "p.fstudio.yaml"), "name: p\nsources: [types/*.yaml]\ndependencies: [minecraft]\n");
        File.WriteAllText(Path.Combine(directory, "types", "Own.yaml"), "struct: Own\nfields:\n  - {name: a, type: u8}\n");
        var project = FormatProject.Load(directory);
        Assert.DoesNotContain(project.Diagnostics, d => d.Severity == Severity.Error);
        Assert.Contains("minecraft", project.Modules.Keys);
        var result = LayoutVerifier.Check(project, iterations: 10);
        Assert.True(result.Ok, string.Join("\n", result.Failures));
        // Vec3 is a struct of the library; checking it by its qualified name is what makes it count.
        Assert.True(result.Checked >= 2, $"Own and the library structs: {string.Join("\n", result.Skipped)}");
        var only = LayoutVerifier.Check(project, ["minecraft.Vec3"], iterations: 10);
        Assert.Equal(1, only.Checked);
        Assert.True(only.Ok, string.Join("\n", only.Failures));
    }

    [Fact]
    public void AStructWithATypeThatContainsItselfIsSkippedNotACrash()
    {
        // Nothing rules out `alias A: B`, `alias B: "A[2]"`; random values used to overflow the stack on it.
        var project = Project("alias: A\ntype: B\n", "alias: B\ntype: \"A[2]\"\n", "struct: U\nfields:\n  - {name: a, type: A}\n", "struct: Fine\nfields:\n  - {name: a, type: u8}\n");
        var result = LayoutVerifier.Check(project, iterations: 3);
        Assert.True(result.Ok, string.Join("\n", result.Failures));
        Assert.Equal(1, result.Checked);
        Assert.Contains(result.Skipped, s => s.StartsWith("U: "));
    }
}
