using System.Globalization;
using Orbit.Domain.Entities;
using Orbit.Domain.Models;
using Orbit.Domain.ValueObjects;

namespace Orbit.Application.Chat;

/// <summary>
/// Where a new item goes when a call names the item that holds it. The call decides: the new item goes inside that item.
/// The card offers the person the two other places, and the server never picks one of them alone.
/// </summary>
public static class HabitPlacementRecommendation
{
    public const string Argument = "placement";

    public static PendingOperationPlacement For(Habit destination, IReadOnlyList<Habit> habits, string? selected = null)
    {
        var children = habits.Count(habit => habit.ParentHabitId == destination.Id && !habit.IsDeleted && !habit.IsCompleted);
        var reason = children > 0 ? "destinationSubHabits" : "newRoutine";
        selected ??= HabitPlacement.SubHabit;
        return new(selected, HabitPlacement.SubHabit, "chat.placement." + reason, Copy(children),
            new[] { HabitPlacement.SubHabit, HabitPlacement.ChecklistItem, HabitPlacement.NewParent }
                .Where(option => option != selected).ToArray(), destination.Id, destination.Title);
    }

    private static Dictionary<string, string> Copy(int children)
    {
        var count = children.ToString(CultureInfo.InvariantCulture);
        var (en, pt) = children switch
        {
            0 => ("Sub-habits let you track each part of your routine.", "Sub-hábitos permitem acompanhar cada parte da sua rotina."),
            1 => ("You already keep a sub-habit here.", "Você já tem um sub-hábito aqui."),
            _ => ($"You already keep {count} sub-habits here.", $"Você já tem {count} sub-hábitos aqui.")
        };
        return new Dictionary<string, string> { ["en"] = en, ["pt-BR"] = pt };
    }
}
