using System.Text.Json;
using System.Xml.Linq;
using FluentAssertions;

namespace Orbit.Infrastructure.Tests.Guards;

/// <summary>
/// Keeps the Stryker.NET diff check whole: each test project that covers src/ has a config that breaks on one
/// surviving mutant, and the pull request job mutates the changed lines of each src/ project.
/// </summary>
public sealed class StrykerConfigGuardTests
{
    private static readonly string Root = FindRoot();

    [Fact]
    public void EachTestProjectOfSrc_HasAStrykerConfigThatBreaksOnOneSurvivor()
    {
        using var tools = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, ".config", "dotnet-tools.json")));
        tools.RootElement.GetProperty("tools").TryGetProperty("dotnet-stryker", out _).Should().BeTrue();

        var testProjects = Directory.EnumerateFiles(Path.Combine(Root, "tests"), "*.csproj", SearchOption.AllDirectories)
            .Where(path => Path.GetFileName(path) != "Orbit.Memory.Tests.csproj" && SrcReferences(path).Count > 0).ToList();
        testProjects.Should().NotBeEmpty();
        foreach (var csproj in testProjects)
        {
            var path = Path.Combine(Path.GetDirectoryName(csproj)!, "stryker-config.json");
            File.Exists(path).Should().BeTrue($"{Path.GetRelativePath(Root, path)} must exist");
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var config = document.RootElement.GetProperty("stryker-config");
            config.GetProperty("mutation-level").GetString().Should().Be("Standard");
            config.GetProperty("thresholds").GetProperty("break").GetInt32().Should().Be(100);
        }
    }

    [Fact]
    public void PullRequestJob_MutatesTheChangedLinesOfEachSrcProject()
    {
        File.ReadAllText(Path.Combine(Root, ".github", "workflows", "test.yml"))
            .Should().Contain("name: Mutation Tests").And.Contain("python3 .github/scripts/mutation_diff.py origin/main");
        var script = File.ReadAllText(Path.Combine(Root, ".github", "scripts", "mutation_diff.py"));
        var srcProjects = Directory.EnumerateFiles(Path.Combine(Root, "src"), "*.csproj", SearchOption.AllDirectories)
            .Select(Path.GetFileNameWithoutExtension).ToList();
        srcProjects.Should().NotBeEmpty();
        foreach (var project in srcProjects)
            script.Should().Contain($"\"{project}\": \"tests/", $"{project} needs a test project in mutation_diff.py");
    }

    private static HashSet<string> SrcReferences(string csproj) =>
        XDocument.Load(csproj).Descendants("ProjectReference")
            .Select(element => element.Attribute("Include")?.Value.Replace('\\', '/') ?? "")
            .Where(include => include.Contains("/src/", StringComparison.Ordinal))
            .ToHashSet(StringComparer.Ordinal);

    private static string FindRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Orbit.slnx")))
            directory = directory.Parent;
        return directory!.FullName;
    }
}
