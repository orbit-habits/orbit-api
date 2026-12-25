using System.Text.Json;
using FluentAssertions;
using Orbit.Domain.Entities;
using Orbit.Infrastructure.AI;

namespace Orbit.Infrastructure.Tests.AI;

public partial class AiInputBudgetTests
{
    [Fact]
    public async Task ChatRequest_DeclaresEachLoopToolInFullUnder20000Tokens()
    {
        var bodies = await LoopBodiesAsync(User.Create("Writer", "core@example.com").Value, "log my run today", ResponsesTestData.Text("done"));
        using var request = JsonDocument.Parse(bodies[0]);
        var tools = request.RootElement.GetProperty("tools");

        tools.EnumerateArray().Should().OnlyContain(tool => tool.GetProperty("type").GetString() == "function");
        var names = tools.EnumerateArray().Select(tool => tool.GetProperty("name").GetString()!).ToArray();
        names.Should().OnlyHaveUniqueItems().And.HaveCount(55).And.Contain("withdraw_changes");
        names.Where(name => name != "withdraw_changes").Should().BeSubsetOf(RegisteredTools().Select(tool => tool.Name));
        var tokens = O200kTokenCounter.Shared.CountTokens(Canonical(tools));
        output.WriteLine($"tools array: {tokens} tokens");
        tokens.Should().BeLessThan(20_000);
    }
}
