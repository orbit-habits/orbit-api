using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Habits.Services;

public static class SkipUndoLogState
{
    public static async Task<string> ReadAsync(
        IGenericRepository<HabitLog> logs, Habit habit, CancellationToken cancellationToken)
    {
        var states = await logs.ProjectAsync(
            log => log.HabitId == habit.Id,
            query => query.IgnoreQueryFilters().OrderBy(log => log.Id)
                .Select(log => new LogState(log.Id, log.UpdatedAtUtc, log.IsDeleted)),
            cancellationToken);
        return Hash(states, habit);
    }

    public static async Task<Dictionary<Guid, string>> ReadManyAsync(
        IGenericRepository<HabitLog> logs, IReadOnlyCollection<Habit> habits, CancellationToken cancellationToken)
    {
        var ids = habits.Select(habit => habit.Id).ToList();
        var rows = await logs.ProjectAsync(
            log => ids.Contains(log.HabitId),
            query => query.IgnoreQueryFilters().OrderBy(log => log.Id)
                .Select(log => new LogRow(log.HabitId, log.Id, log.UpdatedAtUtc, log.IsDeleted)),
            cancellationToken);
        var byHabit = rows.ToLookup(row => row.HabitId, row => new LogState(row.Id, row.UpdatedAtUtc, row.IsDeleted));
        return habits.ToDictionary(habit => habit.Id, habit => Hash(byHabit[habit.Id], habit));
    }

    private static string Hash(IEnumerable<LogState> states, Habit habit)
    {
        var serialized = string.Join('|', states.Select(state => string.Create(
            CultureInfo.InvariantCulture, $"{state.Id}:{state.UpdatedAtUtc.Ticks / 10}:{state.IsDeleted}")));
        var tags = string.Join(',', habit.Tags.Select(tag => tag.Id).Order());
        var goals = string.Join(',', habit.Goals.Select(goal => goal.Id).Order());
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{serialized}|tags:{tags}|goals:{goals}")));
    }

    private sealed record LogRow(Guid HabitId, Guid Id, DateTime UpdatedAtUtc, bool IsDeleted);

    public sealed record LogState(Guid Id, DateTime UpdatedAtUtc, bool IsDeleted);
}
