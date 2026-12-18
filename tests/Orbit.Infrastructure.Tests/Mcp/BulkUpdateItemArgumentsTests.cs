using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Orbit.Api.Mcp.Tools;

namespace Orbit.Infrastructure.Tests.Mcp;

public sealed class BulkUpdateItemArgumentsTests
{
    [Fact]
    public void ToArgs_CarriesTheLinkFieldsAndOmitsTheAbsentOnes()
    {
        using var updates = JsonDocument.Parse("{\"start_date\":\"2026-12-20\"}");
        var tag = Guid.NewGuid().ToString();
        var parent = Guid.NewGuid().ToString();

        var args = McpToolHelpers.ToArgs([
            new BulkUpdateItemDto("h1", updates.RootElement.Clone(), [tag], [], parent, false),
            new BulkUpdateItemDto("h2", updates.RootElement.Clone())]).ToList();

        var first = JsonSerializer.SerializeToNode(args[0])!.AsObject();
        first["tag_ids"]!.AsArray().Select(node => node!.GetValue<string>()).Should().Equal(tag);
        first["goal_ids"]!.AsArray().Should().BeEmpty();
        first["parent_habit_id"]!.GetValue<string>().Should().Be(parent);
        first["clear_parent"]!.GetValue<bool>().Should().BeFalse();
        first["updates"]!["start_date"]!.GetValue<string>().Should().Be("2026-12-20");
        JsonSerializer.SerializeToNode(args[1])!.AsObject().Select(pair => pair.Key).Should().BeEquivalentTo(["habit_id", "updates"]);
    }

    [Fact]
    public void TheItemDto_ReadsTheLinkFieldsByTheirJsonNames()
    {
        var item = JsonSerializer.Deserialize<BulkUpdateItemDto>(
            "{\"habit_id\":\"h\",\"updates\":{},\"tag_ids\":[\"t\"],\"goal_ids\":[],\"parent_habit_id\":\"p\",\"clear_parent\":true}")!;

        item.TagIds.Should().Equal("t");
        item.GoalIds.Should().BeEmpty();
        item.ParentHabitId.Should().Be("p");
        item.ClearParent.Should().BeTrue();
    }
}
