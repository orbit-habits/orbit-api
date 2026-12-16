using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Application.Habits.Commands;

namespace Orbit.Application.Tests.Chat;

public sealed class BulkUpdateHabitsLinkFieldsTests
{
    [Fact]
    public void TheSchema_ShowsTheLinkFieldsInEachItemAndStartDateInUpdates()
    {
        var schema = JsonSerializer.SerializeToNode(new BulkUpdateHabitsTool(null!).GetParameterSchema())!;
        var items = schema["properties"]!["items"]!;
        items["maxItems"]!.GetValue<int>().Should().Be(AppConstants.MaxBulkOperationSize);
        var properties = items["items"]!["properties"]!.AsObject();
        properties.Select(property => property.Key).Should().Contain(["habit_id", "updates", "tag_ids", "goal_ids", "parent_habit_id", "clear_parent"]);
        properties["updates"]!["properties"]!.AsObject().ContainsKey("start_date").Should().BeTrue();
        properties["tag_ids"]!["type"]!.GetValue<string>().Should().Be("array");
    }

    [Fact]
    public void TheParser_ReadsTheLinkFieldsAndKeepsAnEmptyListAsAClear()
    {
        var tag = Guid.NewGuid();
        var parent = Guid.NewGuid();
        using var json = JsonDocument.Parse($$"""
            [
              {"habit_id":"{{Guid.NewGuid()}}","updates":{},"tag_ids":["{{tag}}"],"goal_ids":[],"parent_habit_id":"{{parent}}"},
              {"habit_id":"{{Guid.NewGuid()}}","updates":{"start_date":"2026-12-20"},"clear_parent":true},
              {"habit_id":"{{Guid.NewGuid()}}","updates":{"title":"New"},"tag_ids":null}
            ]
            """);

        var (items, error) = BulkHabitItemParser.Parse(json.RootElement);

        error.Should().BeNull();
        items![0].TagIds.Should().Equal(tag);
        items[0].GoalIds.Should().BeEmpty();
        items[0].ParentHabitId.Should().Be(parent);
        items[1].ClearParent.Should().BeTrue();
        items[1].Changes.StartDate.Should().Be(new DateOnly(2026, 12, 20));
        items[2].TagIds.Should().BeNull();
    }

    [Theory]
    [InlineData("{\"updates\":{},\"tag_ids\":[\"nope\"]}")]
    [InlineData("{\"updates\":{},\"goal_ids\":\"x\"}")]
    [InlineData("{\"updates\":{},\"parent_habit_id\":5}")]
    [InlineData("{\"updates\":{},\"clear_parent\":\"yes\"}")]
    [InlineData("{\"updates\":{}}")]
    public void TheParser_RefusesABadLinkFieldOrAnItemWithNoChange(string item)
    {
        using var json = JsonDocument.Parse($"[{item.Insert(1, $"\"habit_id\":\"{Guid.NewGuid()}\",")}]");

        BulkHabitItemParser.Parse(json.RootElement).Items.Should().BeNull();
    }
}
