using System.Text.Json;
using FluentAssertions;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Tools;

namespace Orbit.Infrastructure.Tests.AI;

/// <summary>
/// Each write tool that takes a habit is a day kind of <see cref="HabitDaySlots"/> or is named in the list of tools that act on no day,
/// so a new tool that logs, undoes or skips a habit on a date cannot reach a preview that the rule does not know.
/// </summary>
public sealed class HabitDaySlotsCoverageTests
{
    private static bool TakesAHabit(JsonElement properties)
    {
        if (properties.ValueKind != JsonValueKind.Object)
            return false;
        if (properties.TryGetProperty("habit_id", out _) || properties.TryGetProperty("habit_ids", out _))
            return true;
        return properties.TryGetProperty("items", out var items) && items.TryGetProperty("items", out var item)
            && item.TryGetProperty("properties", out var fields) && fields.TryGetProperty("habit_id", out _);
    }

    [Fact]
    public void EveryWriteToolThatTakesAHabitIsADayKindOrActsOnNoDay()
    {
        var unknown = new List<string>();
        foreach (var tool in new AiToolRegistry(StrictChatToolSchemaTests.AllTools()).GetAll().Where(tool => !tool.IsReadOnly && tool is not IMcpOnlyAiTool))
        {
            var schema = JsonSerializer.SerializeToElement(tool.GetParameterSchema());
            if (schema.TryGetProperty("properties", out var properties) && TakesAHabit(properties)
                && !HabitDaySlots.Tools.ContainsKey(tool.Name) && !HabitDaySlots.ActOnNoDay.Contains(tool.Name))
                unknown.Add(tool.Name);
        }

        unknown.Should().BeEmpty("a write tool that takes a habit is a day kind of HabitDaySlots.Tools or is named in HabitDaySlots.ActOnNoDay");
    }

    [Fact]
    public void EachNamedToolIsAWriteToolOfTheRegistryAndNoToolIsInBothLists()
    {
        var registry = new AiToolRegistry(StrictChatToolSchemaTests.AllTools());
        foreach (var name in HabitDaySlots.Tools.Keys.Concat(HabitDaySlots.ActOnNoDay))
        {
            registry.GetTool(name).Should().NotBeNull(name);
            registry.GetTool(name)!.IsReadOnly.Should().BeFalse(name);
        }

        HabitDaySlots.Tools.Keys.Intersect(HabitDaySlots.ActOnNoDay).Should().BeEmpty();
    }
}
