using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Infrastructure.Persistence;

public sealed class HabitSkipUndoWriter(OrbitDbContext context, HabitScheduleSnapshotStore? snapshots = null)
    : IHabitSkipUndoWriter
{
    public async Task SaveAsync(Habit habit, DateTime expectedUpdatedAtUtc, CancellationToken cancellationToken)
    {
        if (!context.Database.IsRelational())
        {
            var current = await context.Entry(habit).GetDatabaseValuesAsync(cancellationToken);
            if (current is null || current.GetValue<DateTime>(nameof(Habit.UpdatedAtUtc)).Ticks / 10
                != expectedUpdatedAtUtc.Ticks / 10)
                throw new DbUpdateConcurrencyException("Habit changed before its skip could be undone.");
            return;
        }

        await UpdateRowAsync(habit, expectedUpdatedAtUtc, cancellationToken);

        await context.Entry(habit).ReloadAsync(cancellationToken);
        snapshots?.Invalidate();
    }

    public async Task SaveManyAsync(
        IReadOnlyList<(Habit Habit, DateTime ExpectedUpdatedAtUtc)> habits, CancellationToken cancellationToken)
    {
        if (context.Database.IsNpgsql())
            await UpdateRowsInOneCommandAsync(habits, cancellationToken);

        foreach (var (habit, expectedUpdatedAtUtc) in habits)
        {
            if (!context.Database.IsRelational())
            {
                await SaveAsync(habit, expectedUpdatedAtUtc, cancellationToken);
                continue;
            }

            if (!context.Database.IsNpgsql())
                await UpdateRowAsync(habit, expectedUpdatedAtUtc, cancellationToken);
            context.Entry(habit).State = EntityState.Unchanged;
        }
        snapshots?.Invalidate();
    }

    private async Task UpdateRowsInOneCommandAsync(
        IReadOnlyList<(Habit Habit, DateTime ExpectedUpdatedAtUtc)> habits, CancellationToken cancellationToken)
    {
        var ids = habits.Select(row => row.Habit.Id).ToArray();
        var owners = habits.Select(row => row.Habit.UserId).ToArray();
        var expected = habits.Select(row => row.ExpectedUpdatedAtUtc).ToArray();
        var due = habits.Select(row => row.Habit.NextDueDate).ToArray();
        var starts = habits.Select(row => row.Habit.ScheduledStartDate).ToArray();
        var moved = habits.Select(row => row.Habit.MovedOccurrenceDate).ToArray();
        var completed = habits.Select(row => row.Habit.IsCompleted).ToArray();
        var setAside = habits.Select(row => JsonSerializer.Serialize(row.Habit.SetAsideDates)).ToArray();
        var updatedAt = habits.Select(row => row.Habit.UpdatedAtUtc).ToArray();
        var updated = await context.Database.ExecuteSqlAsync($"""
            UPDATE "Habits" AS h SET "NextDueDate" = v.due, "ScheduledStartDate" = v.start,
                "MovedOccurrenceDate" = v.moved, "IsCompleted" = v.completed, "SetAsideDates" = v.set_aside::jsonb,
                "UpdatedAtUtc" = v.updated_at, "ReminderProbeVersion" = h."ReminderProbeVersion" + 1
            FROM unnest({ids}, {owners}, {expected}, {due}, {starts}, {moved}, {completed}, {setAside}, {updatedAt})
                AS v(id, owner, expected, due, start, moved, completed, set_aside, updated_at)
            WHERE h."Id" = v.id AND h."UserId" = v.owner AND h."UpdatedAtUtc" = v.expected AND NOT h."IsDeleted"
            """, cancellationToken);
        if (updated != habits.Count)
            throw new DbUpdateConcurrencyException("Habit changed before its skip could be undone.");
    }

    private async Task UpdateRowAsync(Habit habit, DateTime expectedUpdatedAtUtc, CancellationToken cancellationToken)
    {
        var updated = await context.Habits.Where(h => h.Id == habit.Id && h.UserId == habit.UserId
                && h.UpdatedAtUtc == expectedUpdatedAtUtc)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(h => h.NextDueDate, habit.NextDueDate)
                .SetProperty(h => h.ScheduledStartDate, habit.ScheduledStartDate)
                .SetProperty(h => h.MovedOccurrenceDate, habit.MovedOccurrenceDate)
                .SetProperty(h => h.IsCompleted, habit.IsCompleted)
                .SetProperty(h => h.SetAsideDates, habit.SetAsideDates)
                .SetProperty(h => h.UpdatedAtUtc, habit.UpdatedAtUtc)
                .SetProperty(h => h.ReminderProbeVersion, h => h.ReminderProbeVersion + 1), cancellationToken);
        if (updated != 1)
            throw new DbUpdateConcurrencyException("Habit changed before its skip could be undone.");
    }
}
