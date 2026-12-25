using System.Linq.Expressions;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Habits.Services;

/// <summary>The columns of a log that a read answer uses. The private note is not one of them, so no read decrypts it.</summary>
public sealed record HabitReadLogRow(
    Guid Id,
    Guid HabitId,
    DateOnly Date,
    decimal Value,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc,
    DateTime? TakenAtUtc,
    DateTime? ReminderAtUtc,
    bool IsSlip);

internal static class HabitReadLogs
{
    /// <summary>
    /// Gives each loaded habit its live logs of the period, in one statement for all habits.
    /// <paramref name="owner"/> is the filter that loaded the habits.
    /// </summary>
    public static async Task AttachAsync(
        IGenericRepository<Habit> repository,
        IReadOnlyCollection<Habit> habits,
        Expression<Func<Habit, bool>> owner,
        DateOnly? from,
        DateOnly? to,
        CancellationToken cancellationToken,
        bool includeDeletedHabits = false)
    {
        if (habits.Count == 0)
            return;

        IQueryable<HabitReadLogRow> Rows(IQueryable<Habit> query)
        {
            var logs = query.SelectMany(habit => habit.Logs).Where(log => !log.IsDeleted);
            if (from is { } first)
                logs = logs.Where(log => log.Date >= first);
            if (to is { } last)
                logs = logs.Where(log => log.Date <= last);
            return logs.Select(log => new HabitReadLogRow(log.Id, log.HabitId, log.Date, log.Value,
                log.CreatedAtUtc, log.UpdatedAtUtc, log.TakenAtUtc, log.ReminderAtUtc, log.IsSlip));
        }

        var rows = includeDeletedHabits
            ? await repository.ProjectIgnoringFiltersAsync(owner, Rows, cancellationToken)
            : await repository.ProjectAsync(owner, Rows, cancellationToken);
        var logsByHabit = rows.ToLookup(row => row.HabitId, row => HabitLog.FromScheduleRead(
            row.Id, row.HabitId, row.Date, row.Value, 0, row.CreatedAtUtc, row.TakenAtUtc, row.ReminderAtUtc,
            updatedAtUtc: row.UpdatedAtUtc, isSlip: row.IsSlip));
        foreach (var habit in habits)
            habit.LoadScheduleLogsForRead(logsByHabit[habit.Id]);
    }
}
