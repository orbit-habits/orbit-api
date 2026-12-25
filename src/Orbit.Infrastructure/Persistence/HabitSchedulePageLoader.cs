using Microsoft.EntityFrameworkCore;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Enums;

namespace Orbit.Infrastructure.Persistence;

public sealed class HabitSchedulePageLoader(OrbitDbContext context) : IHabitSchedulePageLoader
{
    public async Task LoadAsync(
        IReadOnlyCollection<Orbit.Domain.Entities.Habit> habits,
        DateOnly logFrom,
        DateOnly logTo,
        CancellationToken cancellationToken = default)
    {
        if (habits.Count == 0)
            return;

        var ids = habits.Select(habit => habit.Id).ToArray();
        var completedTaskIds = habits
            .Where(habit => habit.Schedule == HabitSchedule.OneTime && habit.IsCompleted)
            .Select(habit => habit.Id).ToArray();
        var snapshots = await context.HabitLogs.AsNoTracking()
            .TagWith("HabitSchedulePageLogs")
            .Where(log => ids.Contains(log.HabitId)
                && (log.Date >= logFrom && log.Date <= logTo
                    || completedTaskIds.Contains(log.HabitId) && log.Value > 0))
            .Select(log => new
            {
                log.Id,
                log.HabitId,
                log.Date,
                log.Value,
                log.CompletionOrdinal,
                log.CreatedAtUtc,
                log.TakenAtUtc,
                log.ReminderAtUtc,
                log.LoggedOnLocalDate
            })
            .ToListAsync(cancellationToken);

        var logsByHabit = snapshots
            .Select(log => Orbit.Domain.Entities.HabitLog.FromScheduleRead(
                log.Id, log.HabitId, log.Date, log.Value, log.CompletionOrdinal, log.CreatedAtUtc, log.TakenAtUtc, log.ReminderAtUtc,
                log.LoggedOnLocalDate))
            .ToLookup(log => log.HabitId);
        foreach (var habit in habits)
            habit.LoadScheduleLogsForRead(logsByHabit[habit.Id]);

        var tags = await context.Habits.AsNoTracking()
            .Where(habit => ids.Contains(habit.Id))
            .SelectMany(habit => habit.Tags, (habit, tag) => new { habit.Id, Tag = tag })
            .OrderBy(row => row.Id)
            .ToListAsync(cancellationToken);
        var goals = await context.Habits.AsNoTracking()
            .Where(habit => ids.Contains(habit.Id))
            .SelectMany(habit => habit.Goals, (habit, goal) => new { habit.Id, Goal = goal })
            .OrderBy(row => row.Id)
            .ToListAsync(cancellationToken);
        var tagsByHabit = tags.ToLookup(row => row.Id, row => row.Tag);
        var goalsByHabit = goals.ToLookup(row => row.Id, row => row.Goal);
        foreach (var habit in habits)
            habit.LoadScheduleRelationsForRead(tagsByHabit[habit.Id], goalsByHabit[habit.Id]);
    }
}
