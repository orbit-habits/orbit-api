using Orbit.Domain.Entities;

namespace Orbit.Application.Habits.Services;

/// <summary>
/// Holds the whole habit list of one account. Ranking and same-title placement methods take this type, so the compiler
/// refuses a list that did not pass through <see cref="Of"/>. A caller can still pass a filtered list to <see cref="Of"/>,
/// so <see cref="Of"/> takes <see cref="IReadOnlyList{T}"/> to refuse a lazy <c>Where</c> and each caller wraps the list in
/// one line at the whole-account read where review sees it.
/// </summary>
public sealed class AccountHabits
{
    private AccountHabits(IReadOnlyList<Habit> habits) => Habits = habits;

    public IReadOnlyList<Habit> Habits { get; }

    public static AccountHabits Of(IReadOnlyList<Habit> wholeAccount)
    {
        ArgumentNullException.ThrowIfNull(wholeAccount);
        return new(wholeAccount);
    }
}
