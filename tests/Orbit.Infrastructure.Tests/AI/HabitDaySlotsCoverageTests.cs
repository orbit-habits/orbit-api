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
    /// <summary>The write tools that take a habit and act on no day of it: they create, edit, move, tag, link, delete or restore the habit, or undo a skip by its id.</summary>
    private static readonly HashSet<string> ActOnNoDay = new(StringComparer.Ordinal)
    {
        "update_habit", "bulk_update_habits", "bulk_reschedule_habits", "bulk_update_habit_emojis", "move_habit", "move_habit_parent",
        "delete_habit", "bulk_delete_habits", "restore_habits", "duplicate_habit", "assign_tags", "update_checklist",
        "link_goals_to_habit", "link_habits_to_goal", "create_goal", "update_goal", "reorder_habits", "undo_skip_habit", "create_habit", "create_sub_habit"
    };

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
        foreach (var tool in AiInputBudgetTests.RegisteredTools().Where(tool => !tool.IsReadOnly && tool is not IMcpOnlyAiTool))
        {
            var schema = JsonSerializer.SerializeToElement(tool.GetParameterSchema());
            if (schema.TryGetProperty("properties", out var properties) && TakesAHabit(properties)
                && !HabitDaySlots.Tools.ContainsKey(tool.Name) && !ActOnNoDay.Contains(tool.Name))
                unknown.Add(tool.Name);
        }

        unknown.Should().BeEmpty("a write tool that takes a habit is a day kind of HabitDaySlots.Tools or is named in ActOnNoDay");
    }

    [Fact]
    public void EachNamedToolIsAWriteToolOfTheRegistryAndNoToolIsInBothLists()
    {
        var registry = new AiToolRegistry(AiInputBudgetTests.RegisteredTools());
        foreach (var name in HabitDaySlots.Tools.Keys.Concat(ActOnNoDay))
        {
            registry.GetTool(name).Should().NotBeNull(name);
            registry.GetTool(name)!.IsReadOnly.Should().BeFalse(name);
        }

        HabitDaySlots.Tools.Keys.Intersect(ActOnNoDay).Should().BeEmpty();
    }
}
