using System.Diagnostics;

namespace FormatStudio.Testing;

/// <summary>A GLSL compiler to SPIR-V: <c>glslc</c> or <c>glslangValidator</c>.</summary>
public sealed class GlslToolchain(string compiler)
{
    public string Compiler { get; } = compiler;

    /// <summary>What to do when <see cref="Find"/> finds no compiler.</summary>
    public const string Missing = "No GLSL compiler: set FORMAT_STUDIO_GLSLC, or put glslc or glslangValidator on the PATH";

    /// <summary><paramref name="path"/>, <c>FORMAT_STUDIO_GLSLC</c>, or glslc or glslangValidator on the PATH; null without one.</summary>
    public static GlslToolchain? Find(string? path = null)
    {
        foreach (var candidate in new[] { path, Environment.GetEnvironmentVariable("FORMAT_STUDIO_GLSLC") })
        {
            if (!string.IsNullOrEmpty(candidate) && File.Exists(candidate)) return new GlslToolchain(candidate);
        }

        var executable = OperatingSystem.IsWindows() ? ".exe" : "";
        foreach (var name in new[] { "glslc", "glslangValidator" })
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var file = Path.Combine(folder, name + executable);
            if (File.Exists(file)) return new GlslToolchain(file);
        }

        return null;
    }

    /// <summary>Compiles a compute shader for Vulkan 1.2.</summary>
    /// <exception cref="GeneratedCodeException">The shader doesn't compile.</exception>
    public byte[] Compile(string source)
    {
        var directory = Path.Combine(Path.GetTempPath(), "format-studio-glsl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var input = Path.Combine(directory, "shader.comp");
            var output = Path.Combine(directory, "shader.spv");
            File.WriteAllText(input, source);
            string[] arguments = Path.GetFileNameWithoutExtension(Compiler).StartsWith("glslang", StringComparison.OrdinalIgnoreCase)
                ? ["-V", "--target-env", "vulkan1.2", "-o", output, input]
                : ["--target-env=vulkan1.2", "-o", output, input];
            var start = new ProcessStartInfo(Compiler) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            using var process = Process.Start(start) ?? throw new GeneratedCodeException($"Could not start {Compiler}");
            var errors = process.StandardError.ReadToEndAsync();
            var messages = process.StandardOutput.ReadToEnd() + errors.Result;
            process.WaitForExit();
            if (process.ExitCode != 0) throw new GeneratedCodeException(string.Join("\n", messages.Split('\n').Take(30)));
            return File.ReadAllBytes(output);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
