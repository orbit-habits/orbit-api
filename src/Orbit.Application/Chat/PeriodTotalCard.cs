using Orbit.Domain.Models;
using Orbit.Application.Habits.Queries;

namespace Orbit.Application.Chat;

/// <summary>
/// The total of one metric over one window. <see cref="HabitTitle"/> names the one habit that the read counts (by its id,
/// or the one habit that its search matched), so the block never reads as an account total. It is null for a read of
/// more than one habit. The field is append-only: an older client ignores it.
/// </summary>
public sealed record PeriodTotalCard(
    string Metric, string Unit, int Value, PeriodHabitMetrics Metrics,
    CompletionSeries Series, Guid? HabitId = null, ReadBlockMetadata? Read = null, string? HabitTitle = null) : ReadBlockCard;
