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
    bool IsComplete = true);
