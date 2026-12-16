using System.Text.Json;
using FluentAssertions;
using ModelContextProtocol.Server;
using Orbit.Api.Mcp.Tools;
using Orbit.Application.Common;

namespace Orbit.Infrastructure.Tests.Mcp;

public class McpBulkItemsSchemaTests
{
    [Theory]
    [InlineData(nameof(HabitTools.BulkUpdateHabits), "habit_id", "updates")]
    [InlineData(nameof(HabitTools.BulkRescheduleHabits), "habit_id", "updates")]
    [InlineData(nameof(HabitTools.BulkLogHabits), "habit_id", "date")]
    [InlineData(nameof(HabitTools.BulkSkipHabits), "habit_id", "date")]
    public void BulkTool_ShowsItemsWithAMaximumOfOneHundredAndNoRequiredFilterForm(string method, params string[] itemFields)
    {
        var tools = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(HabitTools));
        var tool = McpServerTool.Create(typeof(HabitTools).GetMethod(method)!, tools);

        var schema = tool.ProtocolTool.InputSchema;
        var items = schema.GetProperty("properties").GetProperty("items");

        items.GetProperty("maxItems").GetInt32().Should().Be(AppConstants.MaxBulkOperationSize);
        items.GetProperty("items").GetProperty("properties").EnumerateObject().Select(p => p.Name)
            .Should().Contain(itemFields);
        var required = schema.TryGetProperty("required", out var names)
            ? names.EnumerateArray().Select(name => name.GetString()).ToList() : [];
        required.Should().NotContain(["filterJson", "updatesJson", "dueDate", "items"]);
    }
}
