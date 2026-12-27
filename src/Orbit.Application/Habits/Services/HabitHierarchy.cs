using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Habits.Services;

internal static class HabitHierarchy
{
    public static bool WouldCreateCycle(Guid habitId, Guid targetParentId, IReadOnlyDictionary<Guid, Guid?> parentsById)
    {
        Guid? currentId = targetParentId;
        var visited = new HashSet<Guid>();
        while (currentId is not null && visited.Add(currentId.Value))
        {
            if (currentId == habitId)
                return true;
            currentId = parentsById.GetValueOrDefault(currentId.Value);
        }
        return false;
    }

    public static int GetDepth(Guid habitId, IReadOnlyDictionary<Guid, Guid?> parentsById)
    {
        var depth = 0;
        var currentId = parentsById.GetValueOrDefault(habitId);
        while (currentId is not null && parentsById.TryGetValue(currentId.Value, out var parentId))
        {
            depth++;
            currentId = parentId;
        }
        return depth;
    }

    public static int GetSubtreeHeight(Guid habitId, IReadOnlyDictionary<Guid, Guid?> parentsById)
    {
        var childrenByParent = parentsById
            .Where(pair => pair.Value is not null)
            .ToLookup(pair => pair.Value!.Value, pair => pair.Key);
        return MeasureHeight(habitId, childrenByParent);
    }

    private static int MeasureHeight(Guid habitId, ILookup<Guid, Guid> childrenByParent)
    {
        var children = childrenByParent[habitId].ToList();
        return children.Count == 0 ? 0 : 1 + children.Max(childId => MeasureHeight(childId, childrenByParent));
    }

    /// <summary>
    /// Walks a habit and every descendant under it, depth-first, using a lookup of habits keyed by
    /// their <see cref="Habit.ParentHabitId"/>. Cascade soft-delete and restore share this so a parent
    /// operation reaches its whole sub-habit subtree.
    /// </summary>
    public static IEnumerable<Habit> SelfAndDescendants(Habit root, ILookup<Guid?, Habit> childrenByParentId)
    {
        yield return root;
        foreach (var child in childrenByParentId[root.Id])
            foreach (var descendant in SelfAndDescendants(child, childrenByParentId))
                yield return descendant;
    }

    public static IReadOnlyList<Habit> SoftDeleteSubtree(
        Habit root,
        ILookup<Guid?, Habit> childrenByParentId,
        HashSet<Guid> deletedIds,
        DateTime deletedAtUtc)
    {
        var deleted = new List<Habit>();
        foreach (var habit in SelfAndDescendants(root, childrenByParentId))
        {
            if (!deletedIds.Add(habit.Id))
                continue;

            habit.SoftDelete(deletedAtUtc);
            deleted.Add(habit);
        }

        return deleted;
    }

    /// <summary>
    /// A task with no date and a dated habit never share a branch, because no list shows such a sub-habit. The parent can
    /// change its kind while the sub-habit is deleted or completed, so a sub-habit that returns leaves a parent of the other kind.
    /// </summary>
    public static async Task LeaveParentsOfTheOtherKindAsync(
        IReadOnlyCollection<Habit> returning, Guid userId, IGenericRepository<Habit> repository, CancellationToken cancellationToken)
    {
        var parentIds = returning.Where(habit => habit.ParentHabitId.HasValue).Select(habit => habit.ParentHabitId!.Value).Distinct().ToList();
        if (parentIds.Count == 0)
            return;

        var parents = (await repository.FindIgnoringFiltersAsync(
            habit => habit.UserId == userId && parentIds.Contains(habit.Id), cancellationToken: cancellationToken))
            .ToDictionary(habit => habit.Id);
        foreach (var habit in returning)
        {
            if (habit.ParentHabitId is { } parentId && parents.TryGetValue(parentId, out var parent)
                && (parent.Schedule == HabitSchedule.General) != (habit.Schedule == HabitSchedule.General))
                habit.SetParentHabitId(null);
        }
    }

    /// <summary>
    /// The goals to count again when these habits return, read before the restore. The delete of its last live habit
    /// sets a goal to zero, so any other value either counts another live habit or was typed by the person after
    /// that delete. A typed value stays.
    /// </summary>
    public static async Task<List<Guid>> GoalsToSyncOnRestoreAsync(
        IEnumerable<Habit> habits, Guid userId, IGenericRepository<Habit> repository, CancellationToken cancellationToken)
    {
        var goals = habits
            .SelectMany(habit => habit.Goals)
            .Where(goal => !goal.IsDeleted && goal.UserId == userId)
            .DistinctBy(goal => goal.Id)
            .ToLookup(goal => goal.IsProgressDerived || goal.CurrentValue == 0, goal => goal.Id);
        var goalIds = goals[true].ToList();
        var valuedIds = goals[false].ToList();
        if (valuedIds.Count == 0)
            return goalIds;

        var countedIds = await repository.ProjectAsync(
            habit => habit.UserId == userId && habit.Goals.Any(goal => valuedIds.Contains(goal.Id)),
            query => query.SelectMany(habit => habit.Goals).Select(goal => goal.Id),
            cancellationToken);
        goalIds.AddRange(valuedIds.Intersect(countedIds));
        return goalIds;
    }
}
