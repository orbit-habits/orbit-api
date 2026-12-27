using System.Diagnostics;
using System.Reflection;

namespace Orbit.Analyzers.Tests;

/// <summary>
/// Builds a project with one case of each kind of dead code in <c>bench/</c>, so the <c>.editorconfig</c> and the
/// <c>Directory.Build.props</c> of this repository apply to it, and expects the build to refuse each case.
/// https://learn.microsoft.com/dotnet/fundamentals/code-analysis/overview#code-style-analysis
/// </summary>
public sealed class DeadCodeBuildRulesTests
{
    private const string Project = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
            <ImplicitUsings>disable</ImplicitUsings>
            <Nullable>enable</Nullable>
          </PropertyGroup>
        </Project>
        """;

    private const string Source = """
        using System.Text;

        namespace DeadCodeProbe;

        public sealed class Holder(int unread)
        {
            private int _writtenOnly;

            private static void NeverCalled()
            {
            }

            public int Run()
            {
                int declared;
                int assigned = 3;
                return Add(1, 2);
            }

            public void Write() => _writtenOnly = 2;

            private static int Add(int value, int ignored) => value;
        }
        """;

    [Fact]
    public async Task The_build_of_a_project_in_this_repository_refuses_each_kind_of_dead_code()
    {
        var probe = Directory.CreateDirectory(Path.Combine(RepositoryRoot(), "bench", $".dead-code-probe-{Guid.NewGuid():N}"));
        try
        {
            await File.WriteAllTextAsync(Path.Combine(probe.FullName, "DeadCodeProbe.csproj"), Project);
            await File.WriteAllTextAsync(Path.Combine(probe.FullName, "Holder.cs"), Source);

            var (exitCode, output) = await BuildAsync(probe.FullName);

            Assert.NotEqual(0, exitCode);
            foreach (var rule in new[] { "IDE0005", "IDE0051", "IDE0052", "IDE0060", "CS0168", "CS0219", "CS9113" })
                Assert.Contains($"error {rule}", output, StringComparison.Ordinal);
        }
        finally
        {
            probe.Delete(recursive: true);
        }
    }

    private static async Task<(int ExitCode, string Output)> BuildAsync(string directory)
    {
        var startInfo = new ProcessStartInfo(ReadBuildMetadata("DotnetHostPath"))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = directory,
        };
        foreach (var argument in new[] { "build", "--nologo", "-v", "q", "-p:BuildProjectReferences=false", "DeadCodeProbe.csproj" })
            startInfo.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = startInfo };
        process.Start();
        var standardOutput = process.StandardOutput.ReadToEndAsync();
        var standardError = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await standardOutput + await standardError);
    }

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Orbit.slnx")))
                return directory.FullName;
        }
        throw new InvalidOperationException("No Orbit.slnx above the test assembly.");
    }

    private static string ReadBuildMetadata(string key)
    {
        var value = typeof(DeadCodeBuildRulesTests).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .SingleOrDefault(attribute => attribute.Key == key)?.Value;
        if (string.IsNullOrEmpty(value))
            throw new InvalidOperationException($"The build did not record the {key} metadata.");
        return value;
    }
}
