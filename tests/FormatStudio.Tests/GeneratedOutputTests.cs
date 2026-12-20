using FormatStudio.Codegen;
using FormatStudio.Model;
using FormatStudio.Projects;

namespace FormatStudio.Tests;

/// <summary>How <see cref="CodeGeneration"/> writes and checks files that a generator names itself: retained files and unsafe paths.</summary>
public class GeneratedOutputTests
{
    private static (FormatProject Project, CodegenTarget Target, string Directory, string Marker) Setup()
    {
        var directory = TestPaths.NewTempDirectory();
        File.WriteAllText(Path.Combine(directory, "p.fstudio.yaml"), "name: p\nsources: [types/*.yaml]\n");
        Directory.CreateDirectory(Path.Combine(directory, "types"));
        File.WriteAllText(Path.Combine(directory, "types", "A.yaml"), "struct: A\nfields:\n  - x: u8\n");
        var project = FormatProject.Load(directory);
        var target = new CodegenTarget { Name = "cs", Generator = "csharp", Output = "out" };
        return (project, target, directory, project.Generators.Get("csharp").Marker);
    }

    private static GeneratedOutput Output(params (string Path, string Content)[] files)
    {
        var output = new GeneratedOutput();
        foreach (var (path, content) in files) output.Files.Add(new GeneratedFile(path, content));
        return output;
    }

    [Fact]
    public void ARetainedFileIsNeitherRewrittenNorDeletedNorReported()
    {
        var (project, target, directory, marker) = Setup();
        var kept = Path.Combine(directory, "out", "docs", "Kept.md");
        var good = marker + " good version\n";
        Directory.CreateDirectory(Path.GetDirectoryName(kept)!);
        File.WriteAllText(kept, good);

        var output = Output(("New.md", marker + " new\n"));
        output.Retained.Add("docs/Kept.md");
        Assert.Equal([$"missing: {Path.Combine(directory, "out", "New.md")}"], CodeGeneration.Differences(project, target, output));

        var summary = CodeGeneration.Write(project, target, output);
        Assert.Equal([Path.Combine(directory, "out", "New.md")], summary.Written);
        Assert.Empty(summary.Deleted);
        Assert.Empty(summary.Refused);
        Assert.Equal(good, File.ReadAllText(kept));
        Assert.Empty(CodeGeneration.Differences(project, target, output));
    }

    [Fact]
    public void ARetainedFileThatIsMissingIsNotWritten()
    {
        var (project, target, directory, marker) = Setup();
        var output = Output(("New.md", marker + " new\n"));
        output.Retained.Add("Absent.md");
        CodeGeneration.Write(project, target, output);
        Assert.False(File.Exists(Path.Combine(directory, "out", "Absent.md")));
        Assert.Empty(CodeGeneration.Differences(project, target, output));
    }

    [Fact]
    public void WithoutBeingRetainedAStaleFileIsDeleted()
    {
        var (project, target, directory, marker) = Setup();
        var stale = Path.Combine(directory, "out", "Gone.md");
        Directory.CreateDirectory(Path.GetDirectoryName(stale)!);
        File.WriteAllText(stale, marker + " old\n");
        Assert.Equal([$"no longer generated: {stale}"], CodeGeneration.Differences(project, target, Output()));
        Assert.Equal([stale], CodeGeneration.Write(project, target, Output()).Deleted);
        Assert.False(File.Exists(stale));
    }

    [Theory]
    [InlineData("../Outside.md")]
    [InlineData("docs/../../Outside.md")]
    [InlineData("docs\\..\\..\\Outside.md")]
    [InlineData("/Outside.md")]
    [InlineData("\\Outside.md")]
    [InlineData("C:/Outside.md")]
    [InlineData("C:Outside.md")]
    [InlineData("docs/C:/Outside.md")]
    [InlineData("a:b.md")]
    [InlineData("Outside.md:stream")]
    [InlineData("")]
    [InlineData("..")]
    public void GeneratedPathsCannotLeaveTheOutputFolder(string path)
    {
        var (project, target, directory, marker) = Setup();
        var output = Output((path, marker + " x\n"));
        Assert.Throws<FormatDefinitionException>(() => CodeGeneration.Write(project, target, output));
        Assert.Throws<FormatDefinitionException>(() => CodeGeneration.Differences(project, target, output));
        var retained = new GeneratedOutput();
        retained.Retained.Add(path);
        Assert.Throws<FormatDefinitionException>(() => CodeGeneration.Write(project, target, retained));
        Assert.Throws<FormatDefinitionException>(() => CodeGeneration.Differences(project, target, retained));
        Assert.False(File.Exists(Path.Combine(directory, "Outside.md")));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(directory)!, "Outside.md")));
    }

    [Theory]
    [InlineData("../x.md")]
    [InlineData("a/../../x.md")]
    [InlineData("/x.md")]
    [InlineData("")]
    public void ABadPathAfterGoodOnesLeavesTheFolderUntouched(string bad)
    {
        var (project, target, directory, marker) = Setup();
        var existing = Path.Combine(directory, "out", "Old.md");
        Directory.CreateDirectory(Path.GetDirectoryName(existing)!);
        File.WriteAllText(existing, marker + " old\n");
        var stale = Path.Combine(directory, "out", "Stale.md");
        File.WriteAllText(stale, marker + " stale\n");

        var output = Output(("ok.md", marker + " ok\n"), ("sub/ok2.md", marker + " ok\n"), ("Old.md", marker + " new\n"), (bad, marker + " x\n"));
        Assert.Throws<FormatDefinitionException>(() => CodeGeneration.Write(project, target, output));
        Assert.Throws<FormatDefinitionException>(() => CodeGeneration.Differences(project, target, output));

        Assert.False(File.Exists(Path.Combine(directory, "out", "ok.md")));
        Assert.False(Directory.Exists(Path.Combine(directory, "out", "sub")));
        Assert.Equal(marker + " old\n", File.ReadAllText(existing));
        Assert.True(File.Exists(stale));
        Assert.Equal(["Old.md", "Stale.md"], Directory.GetFiles(Path.Combine(directory, "out")).Select(f => Path.GetFileName(f)!).Order().ToArray());
    }

    [Fact]
    public void ABadRetainedPathAfterGoodFilesLeavesTheFolderUntouched()
    {
        var (project, target, directory, marker) = Setup();
        var output = Output(("ok.md", marker + " ok\n"));
        output.Retained.Add("../kept.md");
        Assert.Throws<FormatDefinitionException>(() => CodeGeneration.Write(project, target, output));
        Assert.False(Directory.Exists(Path.Combine(directory, "out")));
    }

    [Fact]
    public void PathsInsideTheFolderAreFine()
    {
        var (project, target, directory, marker) = Setup();
        var summary = CodeGeneration.Write(project, target, Output(("a/b/c.md", marker + " x\n"), ("d/./e.md", marker + " y\n")));
        Assert.Equal(2, summary.Written.Count);
        Assert.True(File.Exists(Path.Combine(directory, "out", "a", "b", "c.md")));
        Assert.True(File.Exists(Path.Combine(directory, "out", "d", "e.md")));
    }

    [Fact]
    public void AnOutputFolderWithATrailingSlashWorks()
    {
        var (project, _, directory, marker) = Setup();
        var target = new CodegenTarget { Name = "cs", Generator = "csharp", Output = "out/" };
        var summary = CodeGeneration.Write(project, target, Output(("x.md", marker + " x\n")));
        Assert.Single(summary.Written);
        Assert.Empty(CodeGeneration.Differences(project, target, Output(("x.md", marker + " x\n"))));
        Assert.True(File.Exists(Path.Combine(directory, "out", "x.md")));
    }
}
