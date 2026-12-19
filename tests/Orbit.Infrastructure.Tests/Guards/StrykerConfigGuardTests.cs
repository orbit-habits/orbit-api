using System.Text.Json;
using FluentAssertions;

namespace Orbit.Infrastructure.Tests.Guards;

/// <summary>Keeps the Stryker.NET diff check on each pull request and at its mutation level. The analyzers keep their own full check in Orbit.Analyzers.Tests.</summary>
public sealed class StrykerConfigGuardTests
{
    [Fact]
    public void DiffCheck_RunsOnEachPullRequest_AtTheStandardLevel()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root!.FullName, "Orbit.slnx")))
            root = root.Parent;
        using var config = JsonDocument.Parse(File.ReadAllText(Path.Combine(root.FullName, "tests", "Orbit.Infrastructure.Tests", "stryker-config.json")));
        var workflow = File.ReadAllText(Path.Combine(root.FullName, ".github", "workflows", "test.yml"));

        config.RootElement.GetProperty("stryker-config").GetProperty("mutation-level").GetString().Should().Be("Standard");
        workflow.Should().Contain("if: github.event_name == 'pull_request' || inputs.mutation_base != ''")
            .And.Contain("node tools/mutation-diff.mjs \"$MUTATION_BASE\" \"${paths[@]}\"");
    }
}
