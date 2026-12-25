using System.Text.Json;
using System.Text.Json.Nodes;
using Orbit.Application.Common;
using Orbit.Application.Habits.Commands;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Enums;
using Orbit.Domain.ValueObjects;
using static Orbit.Application.Chat.Tools.ToolArgumentNames;

namespace Orbit.Application.Chat.Tools.Implementations;

/// <summary>
/// Turns the items of one create call into the rows of two commands, whatever the number of items is: every new item
/// (with its tags, goals, parent and placement) goes into one <see cref="BulkCreateHabitsCommand"/>, and every reused
/// habit (an item with <c>habit_id</c>) goes into one <see cref="BulkUpdateHabitsCommand"/>. A reused habit under a new
/// parent needs the id of that parent, so it holds a <see cref="CreatedNode"/> that the caller resolves once the create ran.
/// </summary>
internal sealed class BulkCreatePlanner
{
    private static readonly Guid PendingParent = Guid.NewGuid();
    private static readonly string[] ReuseOnlyFields =
    [
        HabitId, ParentHabitId, SubHabits, TagNames, TagIds, GoalIds, HabitPlacementRecommendation.Argument,
        "preview_item_id"
    ];

    private readonly List<(JsonElement Source, BulkHabitItem Item)> _detached = [];

    internal List<BulkHabitItem> Creates { get; } = [];

    internal List<PlannedReuse> Reuses { get; } = [];

    internal ToolResult? Error { get; private set; }

    /// <summary>
    /// True when the call links habits (a reused habit, a parent, a placement, a tag id or a goal id). Such a call writes
    /// whole or not at all. A plain call keeps the per-item result, so the person can retry only the item that failed.
    /// </summary>
    internal bool RequiresAll => Reuses.Count > 0 || Creates.Any(HasLinks);

    /// <summary>
    /// The create rows with the schedule of a single create. A call of one habit, and a call that links habits, took the
    /// single create command before the bulk command existed. A plain call of several habits kept the bulk schedule.
    /// </summary>
    internal IReadOnlyList<BulkHabitItem> CreateRows(bool single) =>
        Creates.Select(item => item with { SingleCreateSchedule = single || RequiresAll }).ToList();

    private static bool HasLinks(BulkHabitItem item) =>
        item.ParentHabitId is not null || item.Placement is not null || item.TagIds is { Count: > 0 }
        || item.GoalIds is { Count: > 0 } || (item.SubHabits ?? []).Any(HasLinks);

    /// <summary>The node of a created tree that a reused habit moves under: the index of the root in the create command, then the place in its tree.</summary>
    internal readonly record struct CreatedNode(int Root, int Node);

    /// <summary><c>ParentIsGeneral</c> says if the new parent of the habit has no date. It is null when the parent does not change here.</summary>
    internal sealed record PlannedReuse(BulkHabitItemChanges Changes, CreatedNode? Parent, bool? ParentIsGeneral = null);

    /// <summary>Where one source item went: an index of the create command, or the id of the habit that it reused.</summary>
    internal readonly record struct Placed(int? CreateIndex, Guid? ReusedId);

    private sealed class Counter
    {
        internal int Value;
    }

    /// <summary>Plans one top-level item. It returns null and sets <see cref="Error"/> when the item is refused.</summary>
    internal Placed? Add(JsonElement source, BulkHabitItem item, Guid? parent)
    {
        var placed = Place(source, item, parent);
        while (Error is null && _detached.Count > 0)
        {
            var (detachedSource, detachedItem) = _detached[0];
            _detached.RemoveAt(0);
            Place(detachedSource, detachedItem, null);
        }
        return Error is null ? placed : null;
    }

    private Placed? Place(JsonElement source, BulkHabitItem item, Guid? parent)
    {
        if (!TryPlacement(source, parent, out var placement))
            return Fail("invalid_placement");
        if (placement == HabitPlacement.ChecklistItem)
        {
            Creates.Add(item with { ParentHabitId = parent, Placement = placement, SubHabits = null });
            return new(Creates.Count - 1, null);
        }
        if (placement == HabitPlacement.NewParent)
            parent = null;

        if (source.TryGetProperty(HabitId, out var idElement))
        {
            if (!TryReusedId(idElement, out var reusedId))
                return Fail("habit_choice_required");
            AddReuse(source, item, reusedId, parent, null, null);
            if (Error is not null || !PlaceChildren(source, item, reusedId))
                return null;
            return new(null, reusedId);
        }

        if (parent is null)
        {
            var folded = FoldTopLevelStartDate(item);
            if (folded.Conflict)
                return Fail(ToolResult.FromFailure(Orbit.Domain.Common.Result.Failure(
                    ErrorCopy.English(ValidationErrorCodes.StartDateDueDateConflict), ValidationErrorCodes.StartDateDueDateConflict)));
            item = folded.Item;
        }
        var slot = Creates.Count;
        Creates.Add(item);
        var built = Build(source, item with { ParentHabitId = parent, Placement = placement }, slot, new Counter(), parent is not null);
        Creates[slot] = built;
        return Error is null ? new(slot, null) : null;
    }

    private BulkHabitItem Build(JsonElement source, BulkHabitItem item, int slot, Counter counter, bool inherits)
    {
        var node = counter.Value++;
        item = Shape(source, item, inherits);
        var sources = Children(source);
        var children = new List<BulkHabitItem>();
        var checklist = new List<ChecklistItem>(item.ChecklistItems ?? []);
        for (var index = 0; index < sources.Count && index < (item.SubHabits?.Count ?? 0); index++)
        {
            var childSource = sources[index];
            var child = item.SubHabits![index];
            if (!TryPlacement(childSource, PendingParent, out var placement))
            {
                Fail("invalid_placement");
                return item;
            }
            if (placement == HabitPlacement.ChecklistItem)
            {
                checklist.Add(new ChecklistItem(child.Title, false));
                continue;
            }
            if (placement == HabitPlacement.NewParent)
            {
                _detached.Add((childSource, child));
                continue;
            }
            if (childSource.TryGetProperty(HabitId, out var idElement))
            {
                if (!TryReusedId(idElement, out var reusedId))
                {
                    Fail("habit_choice_required");
                    return item;
                }
                AddReuse(childSource, child, reusedId, null, new CreatedNode(slot, node), item.IsGeneral);
                if (Error is not null || !PlaceChildren(childSource, child, reusedId))
                    return item;
                continue;
            }
            children.Add(Build(childSource, child, slot, counter, true));
        }
        return item with
        {
            SubHabits = children.Count > 0 ? children : item.SubHabits is null ? null : [],
            ChecklistItems = checklist.Count > 0 || item.ChecklistItems is not null ? checklist : null
        };
    }

    private bool PlaceChildren(JsonElement source, BulkHabitItem item, Guid reusedId)
    {
        var sources = Children(source);
        var children = item.SubHabits ?? [];
        for (var index = 0; index < sources.Count && index < children.Count; index++)
            if (Place(sources[index], children[index], reusedId) is null)
                return false;
        return true;
    }

    private void AddReuse(JsonElement source, BulkHabitItem item, Guid habitId, Guid? parent, CreatedNode? under, bool? underGeneral)
    {
        var patch = JsonNode.Parse(source.GetRawText())!.AsObject();
        foreach (var field in ReuseOnlyFields)
            patch.Remove(field);
        var (changes, error) = BulkHabitToolArguments.ParseUpdateFields(JsonSerializer.SerializeToElement(patch));
        if (error is not null)
        {
            Fail(error);
            return;
        }
        var names = source.TryGetProperty(TagNames, out _) ? item.Tags ?? [] : null;
        var update = new BulkHabitItemChanges(habitId, changes!, ReuseIds(source, TagIds) ?? (names is null ? null : []),
            ReuseIds(source, GoalIds), parent, TagNames: names);
        if (under is not null || update.HasAnyChange)
            Reuses.Add(new PlannedReuse(update, under, underGeneral));
    }

    private static BulkHabitItem Shape(JsonElement source, BulkHabitItem item, bool inherits)
    {
        var emptyDays = source.TryGetProperty("days", out var days) && days.ValueKind == JsonValueKind.Array
            && days.GetArrayLength() == 0;
        return item with
        {
            InheritParentDays = !(inherits && (emptyDays || item.DueDate.HasValue && !item.StartDate.HasValue)),
            TagIds = JsonArgumentParser.ParseGuidArray(source, TagIds),
            GoalIds = JsonArgumentParser.ParseGuidArray(source, GoalIds)
        };
    }

    private static bool TryPlacement(JsonElement source, Guid? parent, out string? placement)
    {
        placement = null;
        if (!source.TryGetProperty(HabitPlacementRecommendation.Argument, out var element))
            return true;
        if (element.ValueKind != JsonValueKind.String || HabitPlacement.Validate(element.GetString(), parent).IsFailure)
            return false;
        placement = element.GetString();
        return true;
    }

    private static bool TryReusedId(JsonElement element, out Guid id)
    {
        id = Guid.Empty;
        return element.ValueKind == JsonValueKind.String && Guid.TryParse(element.GetString(), out id);
    }

    private static Guid[]? ReuseIds(JsonElement source, string field) =>
        source.TryGetProperty(field, out var ids) && ids.ValueKind == JsonValueKind.Array
            ? ids.EnumerateArray().Select(id => Guid.Parse(id.GetString()!)).ToArray() : null;

    private static List<JsonElement> Children(JsonElement source) =>
        source.TryGetProperty(SubHabits, out var children) && children.ValueKind == JsonValueKind.Array
            ? children.EnumerateArray().ToList() : [];

    private Placed? Fail(string error) => Fail(new ToolResult(false, Error: error));

    private Placed? Fail(ToolResult result)
    {
        Error ??= result;
        return null;
    }

    /// <summary>
    /// A one-time task has a due date, so a start date sent for it becomes its due date. The schedule is resolved first,
    /// so a child that repeats on its parent's weekdays never takes this path. A start date that differs from the due date
    /// stays apart and the caller refuses it by name.
    /// </summary>
    private static (BulkHabitItem Item, bool Conflict) FoldTopLevelStartDate(BulkHabitItem item)
    {
        if (item.StartDate is null)
            return (item, false);
        var schedule = LegacyHabitSchedule.Resolve(item.IsGeneral, item.IsFlexible, item.FrequencyUnit,
            item.FrequencyQuantity, item.IsBadHabit, item.Days, item.IntervalWeeks);
        if (schedule.IsFailure || schedule.Value != HabitSchedule.OneTime)
            return (item, false);
        var (startDate, dueDate) = OneTimeStartDate.Stored(schedule.Value, item.StartDate, item.DueDate);
        return (item with { StartDate = startDate, DueDate = dueDate }, startDate is not null && startDate != DateOnly.MinValue);
    }
}
