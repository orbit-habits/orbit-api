namespace Orbit.Domain.Models;

/// <summary>
/// The days from <paramref name="From"/> on which the account completed a habit that counts for its streak.
/// One request loads them one time and gives them to each streak calculation.
/// </summary>
public sealed record StreakCompletionDates(DateOnly From, IReadOnlySet<DateOnly> Dates)
{
    public StreakCompletionDates With(IEnumerable<DateOnly> added) =>
        this with { Dates = Dates.Concat(added.Where(date => date >= From)).ToHashSet() };
}
