using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Domain.ValueObjects;

namespace Orbit.Application.Habits.Commands;

/// <summary>
/// The existing habits that a bulk create attaches items to, loaded once for the whole call. An item with
/// <see cref="BulkHabitItem.ParentHabitId"/> becomes a child of an existing habit, or a checklist item of it.
/// </summary>
internal sealed class BulkHabitAnchors
{
    private readonly Dictionary<Guid, Habit> _parents;
    private readonly Dictionary<Guid, int> _depths;
    private readonly Dictionary<Guid, int> _nextPositions;
    private readonly Dictionary<Guid, List<string>> _checklistAppends = [];

    private BulkHabitAnchors(
        Dictionary<Guid, Habit> parents, Dictionary<Guid, int> depths, Dictionary<Guid, int> nextPositions)
    {
        _parents = parents;
        _depths = depths;
        _nextPositions = nextPositions;
    }

    internal static bool UsesParent(BulkHabitItem item) =>
        item.ParentHabitId is not null && item.Placement != HabitPlacement.NewParent;

    internal static bool CreatesRoot(BulkHabitItem item) => !UsesParent(item);

    internal static async Task<BulkHabitAnchors> LoadAsync(
        IGenericRepository<Habit> habits, Guid userId, IReadOnlyList<BulkHabitItem> items, bool tracked,
        CancellationToken ct)
    {
        if (!items.Any(UsesParent))
            return new([], [], []);
        var account = tracked
            ? await habits.FindTrackedAsync(h => h.UserId == userId && !h.IsDeleted, ct)
            : await habits.FindAsync(h => h.UserId == userId && !h.IsDeleted, ct);
        var byId = account.ToDictionary(h => h.Id);
        var parentIds = items.Where(UsesParent).Select(item => item.ParentHabitId!.Value).ToHashSet();
        var parents = parentIds.Where(byId.ContainsKey).ToDictionary(id => id, id => byId[id]);
        var depths = parents.Keys.ToDictionary(id => id, id => DepthOf(byId[id], byId));
        var nextPositions = parents.Keys.ToDictionary(id => id,
            id => account.Where(h => h.ParentHabitId == id).Select(h => h.Position ?? -1).DefaultIfEmpty(-1).Max() + 1);
        return new(parents, depths, nextPositions);
    }

    internal Result<IReadOnlyList<BulkHabitSubtree.Node>> Plan(
        Guid userId, BulkHabitItem item, DateOnly today, int rootPosition, int maxDepth,
        CancellationToken ct, out string? field, int weekStartDay = 1)
    {
        field = null;
        if (item.Placement is not null)
        {
            var placement = HabitPlacement.Validate(item.Placement, item.ParentHabitId);
            if (placement.IsFailure)
            {
                field = "Placement";
                return placement.PropagateError<IReadOnlyList<BulkHabitSubtree.Node>>();
            }
        }
        if (!UsesParent(item))
            return BulkHabitSubtree.Build(userId, item, today, rootPosition, maxDepth, ct, out field, weekStartDay: weekStartDay);

        field = "ParentHabitId";
        if (!_parents.TryGetValue(item.ParentHabitId!.Value, out var parent))
            return Result.Failure<IReadOnlyList<BulkHabitSubtree.Node>>(ErrorMessages.ParentHabitNotFound);
        if (item.Placement == HabitPlacement.ChecklistItem)
            return PlanChecklistItem(parent, item);

        var remainingDepth = maxDepth - _depths[parent.Id] - 1;
        if (remainingDepth <= 0)
            return Result.Failure<IReadOnlyList<BulkHabitSubtree.Node>>(ErrorMessages.MaxDepthReached.Format(maxDepth));
        var position = _nextPositions[parent.Id]++;
        return BulkHabitSubtree.Build(userId, item, today, position, remainingDepth, ct, out field, parent, weekStartDay);
    }

    internal void ApplyChecklistAppends()
    {
        foreach (var (parentId, texts) in _checklistAppends)
            foreach (var text in texts)
                _parents[parentId].AppendChecklistItem(text);
    }

    private Result<IReadOnlyList<BulkHabitSubtree.Node>> PlanChecklistItem(Habit parent, BulkHabitItem item)
    {
        var pending = _checklistAppends.GetValueOrDefault(parent.Id)?.Count ?? 0;
        var check = parent.CanAppendChecklistItem(item.Title);
        if (check.IsSuccess && parent.ChecklistItems.Count + pending >= DomainConstants.MaxChecklistItems)
            check = Result.Failure(DomainErrors.ChecklistFull);
        if (check.IsFailure)
            return check.PropagateError<IReadOnlyList<BulkHabitSubtree.Node>>();
        if (!_checklistAppends.TryGetValue(parent.Id, out var texts))
            _checklistAppends[parent.Id] = texts = [];
        texts.Add(item.Title);
        return Result.Success<IReadOnlyList<BulkHabitSubtree.Node>>([]);
    }

    private static int DepthOf(Habit habit, Dictionary<Guid, Habit> byId)
    {
        var depth = 0;
        var parentId = habit.ParentHabitId;
        while (parentId is not null && byId.TryGetValue(parentId.Value, out var parent))
        {
            depth++;
            parentId = parent.ParentHabitId;
        }
        return depth;
    }
}
