using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FluentAssertions;

namespace Orbit.Infrastructure.Tests.Guards;

/// <summary>Keeps the Stryker.NET diff check mapped to every test project that references each src/ project. The analyzers keep their own full check in Orbit.Analyzers.Tests.</summary>
public sealed class StrykerConfigGuardTests
{
    private static readonly string Root = FindRoot();

    [Fact]
    public void EachSrcProject_RunsAgainstEveryReferencingTestProject_WithTheInfrastructureStrykerConfig()
    {
        var script = File.ReadAllText(Path.Combine(Root, "tools", "mutation-diff.mjs"));
        var testProjects = Directory.EnumerateFiles(Path.Combine(Root, "tests"), "*.csproj", SearchOption.AllDirectories)
            .Where(path => Path.GetFileName(path) is not ("Orbit.Memory.Tests.csproj" or "Orbit.Analyzers.Tests.csproj") && SrcReferences(path).Count > 0).ToList();
        testProjects.Should().NotBeEmpty();
        using var config = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, "tests", "Orbit.Infrastructure.Tests", "stryker-config.json")));
        config.RootElement.GetProperty("stryker-config").GetProperty("mutation-level").GetString().Should().Be("Standard");

        foreach (var project in Directory.EnumerateFiles(Path.Combine(Root, "src"), "*.csproj", SearchOption.AllDirectories)
                     .Select(Path.GetFileNameWithoutExtension).Where(name => !name!.StartsWith("Orbit.Analyzers", StringComparison.Ordinal)))
        {
            var referencing = testProjects.Where(csproj => SrcReferences(csproj).Contains(project!))
                .Select(csproj => Path.GetRelativePath(Root, Path.GetDirectoryName(csproj)!).Replace('\\', '/')).ToList();
            var match = Regex.Match(script, $"\"{Regex.Escape(project!)}\"\\s*:\\s*\\[([^\\]]*)\\]");
            match.Success.Should().BeTrue($"{project} needs a test-project list in tools/mutation-diff.mjs");
            Regex.Matches(match.Groups[1].Value, "\"([^\"]+)\"").Select(m => m.Groups[1].Value)
                .Should().BeEquivalentTo(referencing, $"{project} must list every referencing test project");
        }
    }

    private static HashSet<string> SrcReferences(string csproj) => XDocument.Load(csproj).Descendants("ProjectReference")
        .Select(e => e.Attribute("Include")?.Value.Replace('\\', '/') ?? "").Where(i => i.Contains("/src/", StringComparison.Ordinal))
        .Select(Path.GetFileNameWithoutExtension).OfType<string>().ToHashSet(StringComparer.Ordinal);

    private static string FindRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Orbit.slnx")))
            directory = directory.Parent;
        return directory!.FullName;
    }
}
