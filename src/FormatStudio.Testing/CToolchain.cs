using System.Diagnostics;
using FormatStudio.Codegen;

namespace FormatStudio.Testing;

/// <summary>A C compiler to build and run generated C with.</summary>
public sealed class CToolchain(string compiler)
{
    public string Compiler { get; } = compiler;

    /// <summary>What to do when <see cref="Find"/> finds no compiler.</summary>
    public const string Missing = "No C compiler: set FORMAT_STUDIO_CC or CC, or put cc, gcc or clang on the PATH";

    /// <summary>
    /// <paramref name="compiler"/>, <c>FORMAT_STUDIO_CC</c>, <c>CC</c> or the first of <c>cc</c>, <c>gcc</c> and <c>clang</c> on the PATH,
    /// or null when there is none. The compiler must take GCC's options (gcc, clang and their relatives).
    /// </summary>
    public static CToolchain? Find(string? compiler = null)
    {
        foreach (var candidate in new[] { compiler, Environment.GetEnvironmentVariable("FORMAT_STUDIO_CC"), Environment.GetEnvironmentVariable("CC") })
        {
            if (!string.IsNullOrWhiteSpace(candidate) && Locate(candidate) is { } found) return new CToolchain(found);
        }

        foreach (var name in new[] { "cc", "gcc", "clang" })
        {
            if (Locate(name) is { } found) return new CToolchain(found);
        }

        return null;
    }

    private static string? Locate(string program)
    {
        var executable = OperatingSystem.IsWindows() && !program.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? program + ".exe" : program;
        if (Path.IsPathRooted(executable)) return File.Exists(executable) ? executable : null;
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var path = Path.Combine(folder, executable);
            if (File.Exists(path)) return path;
        }

        return null;
    }

    /// <summary>
    /// Writes the generated files and <paramref name="extraFiles"/> (by their paths) to <paramref name="directory"/> and builds
    /// every C file into one program, as C11 with all warnings as errors. Returns the program.
    /// </summary>
    public string Build(GeneratedOutput output, IEnumerable<GeneratedFile> extraFiles, string directory)
    {
        var sources = Path.Combine(directory, "src");
        var files = new List<string>();
        foreach (var file in output.Files.Concat(extraFiles))
        {
            var path = Path.Combine(sources, file.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, file.Content);
            if (path.EndsWith(".c", StringComparison.Ordinal)) files.Add(path);
        }

        var program = Path.Combine(directory, OperatingSystem.IsWindows() ? "harness.exe" : "harness");
        // FORMAT_STUDIO_CFLAGS adds options, e.g. -fsanitize=address,undefined.
        var extra = (Environment.GetEnvironmentVariable("FORMAT_STUDIO_CFLAGS") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var (exit, stdout, stderr) = Execute(Compiler, ["-std=c11", "-Wall", "-Wextra", "-Wpedantic", "-Werror", "-O1", .. extra, "-I", sources, "-o", program, .. files], null);
        if (exit != 0) throw new GeneratedCodeException(string.Join("\n", (stdout + stderr).Split('\n').Take(60)));
        return program;
    }

    /// <summary>Runs a program built by <see cref="Build"/> and returns its output.</summary>
    public string Run(string program, string input)
    {
        var (exit, stdout, stderr) = Execute(program, [], input);
        if (exit != 0) throw new GeneratedCodeException($"The harness failed with exit code {exit}: {stderr}");
        return stdout.Replace("\r\n", "\n");
    }

    private static (int Exit, string Stdout, string Stderr) Execute(string program, IEnumerable<string> arguments, string? input)
    {
        var start = new ProcessStartInfo(program)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new GeneratedCodeException($"Can't start {program}");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (input != null) process.StandardInput.Write(input);
        process.StandardInput.Close();
        process.WaitForExit();
        return (process.ExitCode, stdout.Result, stderr.Result);
    }
}
