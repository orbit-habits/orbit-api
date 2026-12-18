using Orbit.Domain.Common;
using Orbit.Domain.Models;

namespace Orbit.Domain.Interfaces;

public interface IHabitSuggestionService
{
    /// <summary>
    /// Asks the AI for a setup suggestion (emoji, schedule, sub-habit breakdown) for a habit with
    /// the given title, written in the given language. Returns a sanitized suggestion on success, or
    /// a failure when the AI produced no usable output or was unavailable.
    /// </summary>
    Task<Result<HabitSetupSuggestion>> SuggestSetupAsync(string title, string language, CancellationToken ct = default);

    /// <summary>
    /// Asks the AI for the emoji and the schedule only, which is a shorter and faster call than
    /// <see cref="SuggestSetupAsync"/>. The sub-habits and the checklist items of the result are empty,
    /// and <see cref="HabitSetupSuggestion.IsComplete"/> is false.
    /// </summary>
    Task<Result<HabitSetupSuggestion>> SuggestScheduleAsync(string title, string language, CancellationToken ct = default);

    /// <summary>
    /// Asks the AI for the sub-habits and the checklist items only. The schedule fields of the result are
    /// empty, and <see cref="HabitSetupSuggestion.IsComplete"/> is false. Join it with the answer of
    /// <see cref="SuggestScheduleAsync"/> through <see cref="HabitSetupSuggestion.Merge"/>.
    /// </summary>
    Task<Result<HabitSetupSuggestion>> SuggestDetailsAsync(string title, string language, CancellationToken ct = default);
}
