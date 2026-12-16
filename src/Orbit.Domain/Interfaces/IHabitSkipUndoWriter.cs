using Orbit.Domain.Entities;

namespace Orbit.Domain.Interfaces;

public interface IHabitSkipUndoWriter
{
    Task SaveAsync(Habit habit, DateTime expectedUpdatedAtUtc, CancellationToken cancellationToken);

    /// <summary>Writes the undone schedule of every habit in one transaction without a read for each habit.</summary>
    Task SaveManyAsync(IReadOnlyList<(Habit Habit, DateTime ExpectedUpdatedAtUtc)> habits, CancellationToken cancellationToken);
}
