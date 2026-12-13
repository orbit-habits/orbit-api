using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FluentAssertions;

namespace Orbit.Infrastructure.Tests.Guards;

/// <summary>Keeps each src/ project mapped to every referencing test project with break 100 in Stryker.NET.</summary>
public sealed class StrykerConfigGuardTests
{
    private static readonly string Root = FindRoot();

    [Fact]
    public void EachTestProjectOfSrc_HasAStrykerConfigThatBreaksOnOneSurvivor()
    {
        var testProjects = TestProjects();
        testProjects.Should().NotBeEmpty();
        foreach (var csproj in testProjects)
        {
            var path = Path.Combine(Path.GetDirectoryName(csproj)!, "stryker-config.json");
            File.Exists(path).Should().BeTrue($"{Path.GetRelativePath(Root, path)} must exist");
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            document.RootElement.GetProperty("stryker-config").GetProperty("thresholds").GetProperty("break").GetInt32().Should().Be(100);
        }
    }

    [Fact]
    public void PullRequestJob_MutatesTheChangedLinesOfEachSrcProject()
    {
        File.ReadAllText(Path.Combine(Root, ".github", "workflows", "test.yml"))
            .Should().Contain("name: Mutation Tests").And.Contain("mutation_base").And.Contain("mutation_paths")
            .And.Contain("node tools/mutation-diff.mjs").And.Contain("origin/main");
        var script = File.ReadAllText(Path.Combine(Root, "tools", "mutation-diff.mjs"));
        script.Should().Contain("`src/${project}`").And.Contain("\"--config-file\"").And.Contain("\"--test-project\"");
        var testProjects = TestProjects();
        var srcProjects = Directory.EnumerateFiles(Path.Combine(Root, "src"), "*.csproj", SearchOption.AllDirectories)
            .Select(Path.GetFileNameWithoutExtension).OfType<string>().ToList();
        srcProjects.Should().NotBeEmpty();
        foreach (var project in srcProjects)
        {
            var referencing = testProjects.Where(csproj => SrcReferences(csproj).Contains(project))
                .Select(csproj => Path.GetRelativePath(Root, Path.GetDirectoryName(csproj)!).Replace('\\', '/')).ToList();
            referencing.Should().NotBeEmpty($"{project} needs a referencing test project");
            var match = Regex.Match(script, $"\"{Regex.Escape(project)}\"\\s*:\\s*\\[([^\\]]*)\\]");
            match.Success.Should().BeTrue($"{project} needs a test-project list in tools/mutation-diff.mjs");
            Regex.Matches(match.Groups[1].Value, "\"([^\"]+)\"").Select(m => m.Groups[1].Value)
                .Should().BeEquivalentTo(referencing, $"{project} must list every referencing test project in tools/mutation-diff.mjs");
        }
    }

    private static List<string> TestProjects() => Directory.EnumerateFiles(Path.Combine(Root, "tests"), "*.csproj", SearchOption.AllDirectories)
        .Where(path => Path.GetFileName(path) != "Orbit.Memory.Tests.csproj" && SrcReferences(path).Count > 0).ToList();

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
