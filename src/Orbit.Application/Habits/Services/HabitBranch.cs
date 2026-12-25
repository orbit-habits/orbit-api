using Microsoft.EntityFrameworkCore;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Habits.Services;

public sealed record HabitLink(Guid Id, Guid? ParentId);

public sealed record HabitLastPosition(Guid? ParentId, int Position);

/// <summary>
/// Reads only the branch that a change of one habit needs: the parents above it, the sub-habits below it and the last
/// position beside it. The cost follows the depth of the branch and never the count of habits of the account.
/// </summary>
internal static class HabitBranch
{
    /// <summary>The position after the last habit with this parent. A null parent stands for the top habits.</summary>
    public static async Task<int> NextPositionAsync(
        IGenericRepository<Habit> repository, Guid userId, Guid? parentId, CancellationToken ct)
    {
        var last = await repository.ProjectAsync(
            habit => habit.UserId == userId && habit.ParentHabitId == parentId && !habit.IsDeleted,
            query => query.OrderByDescending(habit => habit.Position ?? -1).Select(habit => habit.Position ?? -1).Take(1), ct);
        return last.Count == 0 ? 0 : last[0] + 1;
    }

    public static async Task<Dictionary<Guid, int>> NextPositionsAsync(
        IGenericRepository<Habit> repository, Guid userId, IReadOnlyCollection<Guid> parentIds, CancellationToken ct)
    {
        var last = await repository.ProjectAsync(
            habit => habit.UserId == userId && habit.ParentHabitId != null && parentIds.Contains(habit.ParentHabitId.Value) && !habit.IsDeleted,
            query => query.GroupBy(habit => habit.ParentHabitId)
                .Select(group => new HabitLastPosition(group.Key, group.Max(habit => habit.Position ?? -1))), ct);
        var next = parentIds.Distinct().ToDictionary(id => id, _ => 0);
        foreach (var row in last)
            next[row.ParentId!.Value] = row.Position + 1;
        return next;
    }

    /// <summary>How many live sub-habits the parent has, and the position after the last one.</summary>
    public static async Task<(int Count, int NextPosition)> SubHabitsAsync(
        IGenericRepository<Habit> repository, Guid userId, Guid parentId, CancellationToken ct)
    {
        var positions = await repository.ProjectAsync(
            habit => habit.UserId == userId && habit.ParentHabitId == parentId && !habit.IsDeleted,
            query => query.Select(habit => habit.Position ?? -1), ct);
        return (positions.Count, positions.Count == 0 ? 0 : positions.Max() + 1);
    }

    /// <summary>Each habit on the way from these habits to the top, with its parent. One statement reads one level.</summary>
    public static async Task<Dictionary<Guid, Guid?>> UpwardAsync(
        IGenericRepository<Habit> repository, Guid userId, IEnumerable<HabitLink> habits, CancellationToken ct)
    {
        var links = new Dictionary<Guid, Guid?>();
        var level = habits.ToList();
        while (level.Count > 0)
        {
            foreach (var link in level)
                links[link.Id] = link.ParentId;
            var parentIds = level.Where(link => link.ParentId is { } id && !links.ContainsKey(id))
                .Select(link => link.ParentId!.Value).Distinct().ToArray();
            level = parentIds.Length == 0 ? [] : [.. await repository.ProjectAsync(
                habit => habit.UserId == userId && parentIds.Contains(habit.Id),
                query => query.Select(habit => new HabitLink(habit.Id, habit.ParentHabitId)), ct)];
        }
        return links;
    }

    /// <summary>Adds each habit below this one, with its parent.</summary>
    public static async Task AddDownwardAsync(
        IGenericRepository<Habit> repository, Guid userId, Guid habitId, Dictionary<Guid, Guid?> links, CancellationToken ct)
    {
        var seen = new HashSet<Guid> { habitId };
        Guid[] level = [habitId];
        while (level.Length > 0)
        {
            var parentIds = level;
            var children = await repository.ProjectAsync(
                habit => habit.UserId == userId && habit.ParentHabitId != null && parentIds.Contains(habit.ParentHabitId.Value),
                query => query.Select(habit => new HabitLink(habit.Id, habit.ParentHabitId)), ct);
            foreach (var child in children)
                links[child.Id] = child.ParentId;
            level = children.Select(child => child.Id).Where(seen.Add).ToArray();
        }
    }

    /// <summary>These habits and every habit below them, tracked for a change.</summary>
    public static async Task<IReadOnlyList<Habit>> LoadTrackedAsync(
        IGenericRepository<Habit> repository, Guid userId, IReadOnlyCollection<Guid> habitIds,
        Func<IQueryable<Habit>, IQueryable<Habit>> includes, CancellationToken ct)
    {
        var loaded = new Dictionary<Guid, Habit>();
        var level = await repository.FindTrackedAsync(habit => habit.UserId == userId && habitIds.Contains(habit.Id), includes, ct);
        while (level.Count > 0)
        {
            var parentIds = level.Where(habit => loaded.TryAdd(habit.Id, habit)).Select(habit => habit.Id).ToArray();
            if (parentIds.Length == 0) break;
            level = await repository.FindTrackedAsync(habit => habit.UserId == userId && habit.ParentHabitId != null
                && parentIds.Contains(habit.ParentHabitId.Value), includes, ct);
        }
        return [.. loaded.Values];
    }
}
