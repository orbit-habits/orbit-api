using Microsoft.EntityFrameworkCore;
using Orbit.Application.Common;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Habits.Commands;

/// <summary>The repositories and the settings that the links of a per-habit bulk update read.</summary>
internal sealed record BulkUpdateLinkPorts(
    IGenericRepository<Tag> Tags,
    IGenericRepository<Goal> Goals,
    IAppConfigService Config);

/// <summary>
/// The tags, goals and habit tree that the items of a per-habit bulk update link to, loaded once for the whole call:
/// one query for the tags that the items name, one for the goals, one for the habits of the account. The items resolve in
/// request order over one in-memory tree, so an item sees the moves of the items before it.
/// </summary>
internal sealed class BulkHabitUpdateLinks
{
    private readonly Dictionary<Guid, Tag> _tags = [];
    private readonly Dictionary<string, Tag> _tagsByName = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _ambiguousNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Tag> _newTags = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Guid, Goal> _goals = [];
    private readonly Dictionary<Guid, Habit> _account = [];
    private readonly Dictionary<Guid, Guid?> _parentOf = [];
    private readonly Dictionary<Guid, bool> _isGeneral = [];
    private int _maxTags = AppConstants.MaxTagsPerHabit;
    private int _maxDepth = AppConstants.MaxHabitDepth;

    internal static async Task<BulkHabitUpdateLinks> LoadAsync(
        BulkUpdateLinkPorts ports, IGenericRepository<Habit> habits, Guid userId,
        IReadOnlyList<BulkHabitItemChanges> items, IReadOnlyCollection<Habit> targets, DateOnly today,
        bool tracked, CancellationToken ct)
    {
        var links = new BulkHabitUpdateLinks();
        if (items.Any(item => item.HasTagInput))
        {
            links._maxTags = await ports.Config.GetAsync(AppConfigKeys.MaxTagsPerHabit, AppConstants.MaxTagsPerHabit, ct);
            var tagIds = items.SelectMany(item => item.TagIds ?? []).Distinct().ToArray();
            var byName = items.Any(item => item.TagNames is { Count: > 0 });
            if (tagIds.Length > 0 || byName)
            {
                var tags = tracked
                    ? await ports.Tags.FindTrackedAsync(tag => tag.UserId == userId && !tag.IsDeleted && (byName || tagIds.Contains(tag.Id)), ct)
                    : await ports.Tags.FindAsync(tag => tag.UserId == userId && !tag.IsDeleted && (byName || tagIds.Contains(tag.Id)), ct);
                foreach (var tag in tags)
                {
                    links._tags[tag.Id] = tag;
                    if (!links._tagsByName.TryAdd(tag.Name, tag))
                        links._ambiguousNames.Add(tag.Name);
                }
            }
        }

        var goalItems = items.Where(item => item.GoalIds is not null).Select(item => item.HabitId).ToHashSet();
        var goalIds = items.SelectMany(item => item.GoalIds ?? [])
            .Concat(targets.Where(habit => goalItems.Contains(habit.Id)).SelectMany(habit => habit.Goals.Select(goal => goal.Id)))
            .Distinct().ToArray();
        if (goalIds.Length > 0)
        {
            var cutoff = HabitMetricsCalculator.GetStreakLogCutoff(today);
            Func<IQueryable<Goal>, IQueryable<Goal>> include = query =>
                query.Include(goal => goal.Habits).ThenInclude(habit => habit.Logs.Where(log => log.Date >= cutoff));
            var goals = tracked
                ? await ports.Goals.FindTrackedAsync(goal => goalIds.Contains(goal.Id) && goal.UserId == userId && !goal.IsDeleted, include, ct)
                : await ports.Goals.FindAsync(goal => goalIds.Contains(goal.Id) && goal.UserId == userId && !goal.IsDeleted, include, ct);
            foreach (var goal in goals)
                links._goals[goal.Id] = goal;
        }

        if (items.Any(item => item.ParentHabitId.HasValue || item.ClearParent))
        {
            links._maxDepth = await ports.Config.GetAsync(AppConfigKeys.MaxHabitDepth, AppConstants.MaxHabitDepth, ct);
            foreach (var habit in await habits.FindAsync(habit => habit.UserId == userId, ct))
            {
                links._account[habit.Id] = habit;
                links._parentOf[habit.Id] = habit.ParentHabitId;
                links._isGeneral[habit.Id] = habit.Schedule == HabitSchedule.General;
            }
        }
        return links;
    }

    internal bool HasTree => _account.Count > 0;

    /// <summary>
    /// The first broken link of an item, or the final parent of the item once every link passes. A passing item takes its
    /// place in the tree, so the items after it see its move.
    /// </summary>
    internal (Result Result, string? Field, Guid? FinalParentId) Check(
        Habit habit, HabitUpdateParams update, BulkHabitItemChanges item, Guid userId)
    {
        if (item.ClearParent && item.ParentHabitId.HasValue)
            return (Result.Failure(ErrorMessages.ValidationError), "clear_parent", null);

        var tagCheck = CheckTags(item, userId);
        if (tagCheck.Result.IsFailure)
            return (tagCheck.Result, tagCheck.Field, null);

        if (item.GoalIds is { } goalIds)
        {
            var distinct = goalIds.Distinct().ToList();
            if (distinct.Count > AppConstants.MaxGoalsPerHabit)
                return (Result.Failure(ErrorCopy.English(ValidationErrorCodes.HabitGoalLimit), ValidationErrorCodes.HabitGoalLimit),
                    "goal_ids", null);
            if (distinct.Any(id => !_goals.ContainsKey(id)))
                return (Result.Failure(ErrorMessages.GoalNotFound), "goal_ids", null);
        }

        var finalParentId = item.ClearParent ? null : item.ParentHabitId ?? habit.ParentHabitId;
        if (!HasTree)
            return (Result.Success(), null, finalParentId);

        var parentChanged = item.ParentHabitId.HasValue || item.ClearParent;
        if (parentChanged)
        {
            var moveField = item.ClearParent ? "clear_parent" : "parent_habit_id";
            var finalIsGeneral = update.Schedule == HabitSchedule.General;
            if (item.ParentHabitId is { } parentId)
            {
                var parent = _account.GetValueOrDefault(parentId);
                var move = MoveHabitParentCommandHandler.ValidateMoveCore(
                    new MoveHabitParentCommand(userId, habit.Id, parentId), habit, parent, finalIsGeneral,
                    parent is not null && _isGeneral[parent.Id], _parentOf, _maxDepth);
                if (move.IsFailure)
                    return (move, moveField, null);
                var siblings = _parentOf.Count(pair => pair.Value == parentId && pair.Key != habit.Id);
                if (siblings + 1 > AppConstants.MaxSubHabits)
                    return (Result.Failure(ErrorCopy.English(ValidationErrorCodes.SubHabitLimit), ValidationErrorCodes.SubHabitLimit),
                        moveField, null);
            }

            var children = ChildrenMismatch(habit, finalIsGeneral);
            if (children.IsFailure)
                return (children, moveField, null);
        }
        else if (update.Schedule != habit.Schedule)
        {
            var finalIsGeneral = update.Schedule == HabitSchedule.General;
            var general = ParentMismatch(habit.Id, finalIsGeneral);
            if (general.IsSuccess)
                general = ChildrenMismatch(habit, finalIsGeneral);
            if (general.IsFailure)
                return (general, null, null);
        }

        _parentOf[habit.Id] = finalParentId;
        _isGeneral[habit.Id] = update.Schedule == HabitSchedule.General;
        return (Result.Success(), null, finalParentId);
    }

    private Result ParentMismatch(Guid habitId, bool finalIsGeneral) =>
        _parentOf.GetValueOrDefault(habitId) is { } parentId && _isGeneral.TryGetValue(parentId, out var parentGeneral)
            && parentGeneral != finalIsGeneral
            ? Result.Failure(ErrorMessages.GeneralMismatchWithParent)
            : Result.Success();

    private Result ChildrenMismatch(Habit habit, bool finalIsGeneral) =>
        _parentOf.Any(pair => pair.Value == habit.Id && _account.TryGetValue(pair.Key, out var child)
            && _isGeneral[child.Id] != finalIsGeneral
            && !(child.IsCompleted && child.Schedule is HabitSchedule.OneTime or HabitSchedule.General))
            ? Result.Failure(ErrorMessages.GeneralMismatchWithChildren)
            : Result.Success();

    /// <summary>The tags that an item sets: its ids, then its names. A name with no tag yet makes one new tag for the whole call.</summary>
    internal IReadOnlyList<Tag> Tags(BulkHabitItemChanges item)
    {
        var tags = (item.TagIds ?? []).Distinct().Select(id => _tags[id]).ToList();
        foreach (var name in (item.TagNames ?? []).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var tag = _tagsByName.GetValueOrDefault(name) ?? _newTags[name];
            if (tags.All(existing => existing.Id != tag.Id))
                tags.Add(tag);
        }
        return tags;
    }

    /// <summary>The tags that the items created by name, for the handler to add once.</summary>
    internal IReadOnlyCollection<Tag> NewTags => _newTags.Values;

    private (Result Result, string? Field) CheckTags(BulkHabitItemChanges item, Guid userId)
    {
        if (item.TagIds is { } tagIds)
        {
            var distinct = tagIds.Distinct().ToList();
            if (distinct.Count > _maxTags)
                return (Result.Failure(ErrorMessages.MaxTagsPerHabit.Format(_maxTags)), "tag_ids");
            if (distinct.Any(id => !_tags.ContainsKey(id)))
                return (Result.Failure(ErrorMessages.TagNotFound), "tag_ids");
        }
        if (item.TagNames is { Count: > 0 } tagNames)
        {
            var named = CheckTagNames(item, tagNames, userId);
            if (named.IsFailure)
                return (named, "tag_names");
        }
        return (Result.Success(), null);
    }

    private Result CheckTagNames(BulkHabitItemChanges item, IReadOnlyList<string> names, Guid userId)
    {
        var distinct = names.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (distinct.Any(name => _ambiguousNames.Contains(name)))
            return Result.Failure("tag_choice_required");
        var total = (item.TagIds ?? []).Distinct().ToHashSet();
        var created = 0;
        foreach (var name in distinct)
        {
            if (_tagsByName.TryGetValue(name, out var existing))
            {
                total.Add(existing.Id);
                continue;
            }
            if (!_newTags.ContainsKey(name))
            {
                var made = Tag.Create(userId, name, "#7c3aed");
                if (made.IsFailure)
                    return made.PropagateError();
                _newTags[name] = made.Value;
            }
            created++;
        }
        return total.Count + created > _maxTags
            ? Result.Failure(ErrorMessages.MaxTagsPerHabit.Format(_maxTags))
            : Result.Success();
    }

    internal int MaxTags => _maxTags;

    /// <summary>Replaces the goals of a habit and returns the goals that the change touches, for one sync of the whole call.</summary>
    internal IReadOnlyCollection<Guid> ReplaceGoals(Habit habit, IReadOnlyList<Guid> goalIds)
    {
        var affected = habit.Goals.Select(goal => goal.Id).Concat(goalIds).ToHashSet();
        foreach (var existing in habit.Goals.ToList())
            habit.RemoveGoal(existing);
        foreach (var id in goalIds.Distinct())
            habit.AddGoal(_goals[id]);
        return affected;
    }
}
