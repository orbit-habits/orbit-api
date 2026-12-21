using System.Text.Json;
using FluentAssertions;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Models;
using Orbit.Domain.ValueObjects;
using Orbit.Infrastructure.AI;

namespace Orbit.Infrastructure.Tests.AI;

public partial class AiInputBudgetTests
{
    /// <summary>The request of one real chat turn of an account with two habits, built through the handler.</summary>
    private async Task<JsonDocument> ChatRequestAsync(bool ask = false, params string[] flags)
    {
        var transport = new SequenceHandler(ResponsesTestData.Text("done"));
        var user = User.Create("Writer", "core@example.com").Value;
        var date = new DateOnly(2026, 1, 1);
        var habits = new[] { "Run", "Read" }.Select(title =>
            Habit.Create(new HabitCreateParams(HabitSchedule.OneTime, user.Id, title, null, null, DueDate: date)).Value).ToArray();
        var handler = BuildHandler(BuildService(transport), RegisteredTools(), user, habits, date, enabledFlags: flags);
        var command = new ProcessUserChatCommand(user.Id, "log my run today",
            ClientContext: ask ? new AgentClientContext(SupportsParts: true, PartKinds: ["choice", "pickList"]) : null);

        (await handler.Handle(command, default)).IsSuccess.Should().BeTrue();

        return JsonDocument.Parse(transport.Bodies[0]);
    }

    private static IEnumerable<string> DeclaredNames(JsonElement tools) => FunctionDeclarations(tools).Select(tool => tool.GetProperty("name").GetString()!);

    /// <summary>
    /// The tools that the provider counts as input: a deferred function counts only once the model loads it, so a group
    /// counts its name and its description.
    /// </summary>
    private static string ModelVisibleTools(JsonElement tools) => JsonSerializer.Serialize(tools.EnumerateArray().Select(tool =>
        tool.GetProperty("type").GetString() == "namespace"
            ? (object)new { type = "namespace", name = tool.GetProperty("name").GetString(), description = tool.GetProperty("description").GetString() }
            : tool), TokenJson);

    /// <summary>Each function declaration of the request, those loose and those inside a group.</summary>
    private static IEnumerable<JsonElement> FunctionDeclarations(JsonElement tools) => tools.EnumerateArray().SelectMany<JsonElement, JsonElement>(tool =>
        tool.GetProperty("type").GetString() switch
        {
            "function" => [tool],
            "namespace" => tool.GetProperty("tools").EnumerateArray().ToArray(),
            _ => []
        });

    [Fact]
    public async Task ChatRequest_DeclaresTheCoreToolsInFullAndLoadsTheRestOnDemand()
    {
        using var request = await ChatRequestAsync(ask: true);
        var tools = request.RootElement.GetProperty("tools");

        var loose = tools.EnumerateArray().Where(tool => tool.GetProperty("type").GetString() == "function")
            .Select(tool => tool.GetProperty("name").GetString()!).ToArray();
        loose.Should().BeEquivalentTo(ChatToolNamespaces.Core);
        tools.EnumerateArray().Count(tool => tool.GetProperty("type").GetString() == "tool_search").Should().Be(1);
        var groups = tools.EnumerateArray().Where(tool => tool.GetProperty("type").GetString() == "namespace").ToArray();
        groups.Should().NotBeEmpty();
        foreach (var member in groups.SelectMany(group => group.GetProperty("tools").EnumerateArray()))
        {
            member.GetProperty("defer_loading").GetBoolean().Should().BeTrue();
            member.GetProperty("strict").GetBoolean().Should().BeTrue();
        }
        DeclaredNames(tools).Should().OnlyHaveUniqueItems()
            .And.HaveCount(RegisteredTools().Count + 1);
    }

    [Fact]
    public async Task ChatRequest_GroupDescriptionNamesEachToolOfTheGroup()
    {
        using var request = await ChatRequestAsync(ask: true);

        foreach (var group in request.RootElement.GetProperty("tools").EnumerateArray()
            .Where(tool => tool.GetProperty("type").GetString() == "namespace"))
        {
            var description = group.GetProperty("description").GetString()!;
            foreach (var member in group.GetProperty("tools").EnumerateArray())
                description.Should().Contain(member.GetProperty("name").GetString()!);
        }
    }

    [Fact]
    public async Task ChatRequest_ToolDeclarationsStayUnder20000Tokens()
    {
        using var request = await ChatRequestAsync(ask: true);

        var tokens = O200kTokenCounter.Shared.CountTokens(ModelVisibleTools(request.RootElement.GetProperty("tools")));
        if (Environment.GetEnvironmentVariable("ORBIT_DUMP_CHAT_REQUEST") is { Length: > 0 } dump)
            File.WriteAllText(dump, request.RootElement.GetRawText());

        output.WriteLine($"tools array: {tokens} tokens");
        tokens.Should().BeLessThan(20_000, "the declarations of 74 tools took 37,511 tokens on each model round");
    }

    [Fact]
    public void EveryRegisteredToolIsCoreOrInOneGroup()
    {
        var names = RegisteredTools().Select(tool => tool.Name).ToArray();

        foreach (var name in names)
            (ChatToolNamespaces.Core.Contains(name) ^ ChatToolNamespaces.GroupOf(name) is not null).Should().BeTrue(
                $"{name} must be a core tool or belong to exactly one group");
        ChatToolNamespaces.Core.Where(name => name != PlanToolDeclaration.Name).Should().BeSubsetOf(names);
        ChatToolNamespaces.For(names).SelectMany(group => group.ToolNames).Should().OnlyHaveUniqueItems();
    }

    /// <summary>
    /// The <c>ai_change_plan</c> path declares <c>bulk_create_habits</c> in place of <c>create_habit</c>. When that kind loaded
    /// on demand, the model sent "Add a dentist appointment tomorrow" as an edit of a habit that does not exist. When only the
    /// edit of many habits loaded on demand, "delete two of them and rename the other 4" renamed one habit.
    /// </summary>
    [Fact]
    public async Task ChangePlanRequest_DeclaresEachChangeOfHabitsInFullUnder20000Tokens()
    {
        using var request = await ChatRequestAsync(ask: true, FeatureFlagKeys.AiChangePlan);
        var tools = request.RootElement.GetProperty("tools");

        var loose = tools.EnumerateArray().Where(tool => tool.GetProperty("type").GetString() == "function")
            .Select(tool => tool.GetProperty("name").GetString()!).ToArray();
        loose.Should().BeEquivalentTo(ChatToolNamespaces.Core.Where(name => name != PlanToolDeclaration.Name)
            .Select(ChangeKinds.KindOf).Concat(ChatToolNamespaces.CoreKinds).Distinct());
        var tokens = O200kTokenCounter.Shared.CountTokens(ModelVisibleTools(tools));
        output.WriteLine($"change plan tools array: {tokens} tokens");
        tokens.Should().BeLessThan(20_000);
    }
}
