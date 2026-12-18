using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Habits.Services;

public sealed record CleanRunSource(Guid HabitId, DateOnly StartDate, DateOnly? EndDate, DateOnly? LastSlipDate);

/// <summary>
/// Counts the current run of clean days of each habit to avoid: the finished days with no slip since
/// the start date or the last slip. Today is not finished, so it does not count.
/// </summary>
public static class HabitCleanDays
{
    public static int Count(DateOnly startDate, DateOnly? lastSlipDate, DateOnly? endDate, DateOnly today)
    {
        var firstCleanDay = lastSlipDate >= startDate ? lastSlipDate.Value.DayNumber + 1 : startDate.DayNumber;
        var endExclusive = endDate < today ? endDate.Value.DayNumber + 1 : today.DayNumber;
        return Math.Max(0, endExclusive - firstCleanDay);
    }

    /// <summary>
    /// Reads every running habit to avoid of the user with its last slip in one query.
    /// </summary>
    public static async Task<IReadOnlyDictionary<Guid, int>> LoadAsync(
        IGenericRepository<Habit> habitRepository, Guid userId, DateOnly today, CancellationToken cancellationToken)
    {
        var runs = await habitRepository.ProjectAsync(
            habit => habit.UserId == userId && habit.IsBadHabit && !habit.IsCompleted
                && habit.Schedule != HabitSchedule.OneTime,
            query => query.Select(habit => new CleanRunSource(
                habit.Id,
                habit.StartDate,
                habit.EndDate,
                habit.Logs.Where(log => !log.IsDeleted && log.Value > 0 && log.Date <= today)
                    .Max(log => (DateOnly?)log.Date))),
            cancellationToken);
        return runs.ToDictionary(run => run.HabitId, run => Count(run.StartDate, run.LastSlipDate, run.EndDate, today));
    }
}
