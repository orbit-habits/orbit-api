using System.Text.Json;
using FluentAssertions;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Tools;

namespace Orbit.Infrastructure.Tests.AI;

/// <summary>A write tool that takes a habit id is a day kind of <see cref="HabitDaySlots"/> or is named here as one that acts on no day.</summary>
public sealed class HabitDaySlotsCoverageTests
{
    private static readonly string[] ActOnNoDay =
    [
        "assign_tags", "bulk_delete_habits", "bulk_reschedule_habits", "bulk_update_habit_emojis", "bulk_update_habits",
        "create_goal", "create_habit", "create_sub_habit", "delete_habit", "duplicate_habit", "link_goals_to_habit",
        "link_habits_to_goal", "move_habit", "move_habit_parent", "restore_habits", "undo_skip_habit", "update_checklist",
        "update_habit"
    ];

    [Fact]
    public void EveryWriteToolThatTakesAHabitIdIsADayKindOfTheRuleOrActsOnNoDay()
    {
        var tools = new AiToolRegistry(StrictChatToolSchemaTests.AllTools()).GetAll()
            .Where(tool => !tool.IsReadOnly && tool is not IMcpOnlyAiTool && TakesAHabitId(JsonSerializer.SerializeToElement(tool.GetParameterSchema())))
            .Select(tool => tool.Name);

        tools.Except(ActOnNoDay).Should().BeEquivalentTo(HabitDaySlots.Tools,
            "a new write tool that takes a habit id joins HabitDaySlots, or ActOnNoDay when it acts on no day");
    }

    private static bool TakesAHabitId(JsonElement schema) =>
        schema.TryGetProperty("properties", out var properties)
        && (properties.TryGetProperty("habit_id", out _) || properties.TryGetProperty("habit_ids", out _)
            || properties.TryGetProperty("items", out var items) && items.TryGetProperty("items", out var entry) && TakesAHabitId(entry));
}
