using Orbit.Domain.Enums;

namespace Orbit.Domain.Models;

/// <param name="IsComplete">
/// True when the answer holds the whole setup. False when only the emoji and the schedule were asked for.
/// </param>
public record HabitSetupSuggestion(
    string? Emoji,
    FrequencyUnit? FrequencyUnit,
    int? FrequencyQuantity,
    IReadOnlyList<DayOfWeek> Days,
    bool IsFlexible,
    int? FlexibleTarget,
    string? DueTime,
    IReadOnlyList<string> SubHabits,
    IReadOnlyList<string> ChecklistItems,
    bool IsComplete = true)
{
    /// <summary>
    /// Joins the answer of the schedule stage with the answer of the details stage into the whole setup.
    /// The result keeps the old shape: every field is present and at most one of the two lists holds items.
    /// </summary>
    public static HabitSetupSuggestion Merge(HabitSetupSuggestion schedule, HabitSetupSuggestion details) =>
        schedule with
        {
            SubHabits = details.SubHabits,
            ChecklistItems = details.SubHabits.Count > 0 ? [] : details.ChecklistItems,
            IsComplete = true,
        };
}
