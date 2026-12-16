using Orbit.Application.Common;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Orbit.Application.Habits.Commands;

/// <summary>
/// The tags and goals that the items of a bulk create link to, loaded once for the whole call:
/// one query for the tags of the user and one for the goals that the items name.
/// </summary>
internal sealed class BulkHabitLinks
{
    private readonly Dictionary<Guid, Tag> _tagsById = [];
    private readonly Dictionary<string, Tag> _tagsByName = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _ambiguousNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Guid, Goal> _goalsById = [];
    private readonly HashSet<Guid> _linkedGoalIds = [];

    internal IReadOnlyCollection<Guid> GoalIds => _linkedGoalIds;

    internal static async Task<BulkHabitLinks> LoadAsync(
        BulkCreateHabitsRepositories repos, Guid userId, IReadOnlyList<BulkHabitSubtree.Node> nodes, DateOnly today,
        CancellationToken ct, bool tracked = true)
    {
        var links = new BulkHabitLinks();
        if (nodes.Any(node => node.Tags.Count > 0 || node.TagIds.Count > 0))
        {
            var tags = tracked
                ? await repos.Tags.FindTrackedAsync(t => t.UserId == userId, ct)
                : await repos.Tags.FindAsync(t => t.UserId == userId, ct);
            foreach (var tag in tags)
            {
                links._tagsById[tag.Id] = tag;
                if (!links._tagsByName.TryAdd(tag.Name, tag))
                    links._ambiguousNames.Add(tag.Name);
            }
        }
        var goalIds = nodes.SelectMany(node => node.GoalIds).Distinct().ToList();
        if (goalIds.Count > 0)
        {
            var cutoff = HabitMetricsCalculator.GetStreakLogCutoff(today);
            Func<IQueryable<Goal>, IQueryable<Goal>> include = query =>
                query.Include(g => g.Habits).ThenInclude(h => h.Logs.Where(log => log.Date >= cutoff));
            var goals = tracked
                ? await repos.Goals.FindTrackedAsync(g => goalIds.Contains(g.Id) && g.UserId == userId && !g.IsDeleted, include, ct)
                : await repos.Goals.FindAsync(g => goalIds.Contains(g.Id) && g.UserId == userId && !g.IsDeleted, include, ct);
            foreach (var goal in goals)
                links._goalsById[goal.Id] = goal;
        }
        return links;
    }

    /// <summary>The first broken link of an item. A sub-habit is named in the error, as every other failure of a sub-habit is.</summary>
    internal Result Check(IReadOnlyList<BulkHabitSubtree.Node> nodes, int maxTags, out string? field)
    {
        field = null;
        foreach (var node in nodes)
        {
            var check = CheckNode(node, maxTags, out field);
            if (check.IsSuccess)
                continue;
            if (node == nodes[0])
                return check;
            field = "SubHabits";
            return BulkHabitSubtree.SubHabitFailure(check, node.Habit.Title);
        }
        return Result.Success();
    }

    private Result CheckNode(BulkHabitSubtree.Node node, int maxTags, out string? field)
    {
        field = "TagIds";
        var tagIds = node.TagIds.Distinct().ToList();
        if (tagIds.Any(id => !_tagsById.TryGetValue(id, out var tag) || tag.IsDeleted))
            return Result.Failure(ErrorMessages.TagNotFound);
        field = "Tags";
        if (node.Tags.Any(tag => _ambiguousNames.Contains(tag.Name)))
            return Result.Failure("tag_choice_required");
        var resolved = tagIds.ToHashSet();
        var extra = node.Tags
            .Where(tag => !_tagsByName.TryGetValue(tag.Name, out var found) || !resolved.Contains(found.Id))
            .Select(tag => tag.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        if (tagIds.Count + extra > maxTags)
            return Result.Failure(ErrorMessages.MaxTagsPerHabit.Format(maxTags));
        field = "GoalIds";
        if (node.GoalIds.Any(id => !_goalsById.ContainsKey(id)))
            return Result.Failure(ErrorMessages.GoalNotFound);
        field = null;
        return Result.Success();
    }

    internal async Task AttachAsync(
        BulkHabitSubtree.Node node, IGenericRepository<Tag> tagRepository, CancellationToken ct)
    {
        foreach (var candidate in node.Tags)
        {
            if (!_tagsByName.TryGetValue(candidate.Name, out var tag))
            {
                tag = candidate;
                await tagRepository.AddAsync(tag, ct);
                _tagsByName[tag.Name] = tag;
            }
            node.Habit.AddTag(tag);
        }
        foreach (var id in node.TagIds)
            node.Habit.AddTag(_tagsById[id]);
        foreach (var id in node.GoalIds)
        {
            node.Habit.AddGoal(_goalsById[id]);
            _linkedGoalIds.Add(id);
        }
    }
}
