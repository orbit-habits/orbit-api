using System.Linq.Expressions;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Goals.Services;

/// <summary>The columns of a log that a streak and a habit rate use. The id keeps two logs of one day apart.</summary>
public sealed record GoalHabitLogRow(Guid Id, Guid HabitId, DateOnly Date, decimal Value);

internal static class GoalHabitLogs
{
    /// <summary>
    /// Gives the linked habits of the goals their live logs of the streak window, in one statement for all goals and with
    /// no note. <paramref name="owner"/> is the filter that loaded the goals.
    /// </summary>
    public static async Task AttachAsync(
        IGenericRepository<Goal> repository,
        IReadOnlyCollection<Goal> goals,
        Expression<Func<Goal, bool>> owner,
        DateOnly userToday,
        CancellationToken cancellationToken)
    {
        if (!goals.Any(goal => goal.Habits.Count > 0))
            return;

        var from = HabitMetricsCalculator.GetStreakLogCutoff(userToday);
        var rows = await repository.ProjectAsync(
            owner,
            query => query.SelectMany(goal => goal.Habits)
                .SelectMany(habit => habit.Logs.Where(log => !log.IsDeleted && log.Date >= from))
                .Select(log => new GoalHabitLogRow(log.Id, log.HabitId, log.Date, log.Value)).Distinct(),
            cancellationToken);
        var logsByHabit = rows.ToLookup(row => row.HabitId, row => HabitLog.FromSummaryRead(row.HabitId, row.Date, row.Value));
        foreach (var habit in goals.SelectMany(goal => goal.Habits))
            habit.LoadScheduleLogsForRead(logsByHabit[habit.Id]);
    }
}
