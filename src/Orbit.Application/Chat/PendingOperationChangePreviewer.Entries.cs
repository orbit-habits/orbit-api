using static Orbit.Application.Chat.Tools.ToolArgumentNames;
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat;

public sealed partial class PendingOperationChangePreviewer
{
    private const string NewParentId = "new_parent_id";
    private const string ParentId = "parent_id";
    private const string ClearParent = "clear_parent";
    private const string TagId = "tag_id";
    private const string TemplateId = "template_id";
    private static readonly string[] ParentFields = [ParentHabitId, NewParentId, ParentId];

    /// <summary>The records that the entries of one call name, each kind read with one query.</summary>
    private sealed record EntryRecords(
        IReadOnlyDictionary<Guid, Habit> Habits,
        IReadOnlyDictionary<Guid, Goal> Goals,
        IReadOnlyDictionary<Guid, Tag> Tags,
        IReadOnlyDictionary<Guid, ChecklistTemplate> Templates)
    {
        /// <summary>True when the person has each record that the entry names.</summary>
        internal bool Holds(JsonElement entry) => entry.ValueKind == JsonValueKind.Object
            && DependencyIds(entry, [HabitId, .. ParentFields]).All(Habits.ContainsKey)
            && DependencyIds(entry, GoalIds).All(Goals.ContainsKey)
            && DependencyIds(entry, TagId, TagIds).All(Tags.ContainsKey)
            && DependencyIds(entry, TemplateId).All(Templates.ContainsKey);
    }

    /// <summary>
    /// The preview of a call that holds one entry for each record: one line for each entry, with the fields of that entry.
    /// An entry that names an unknown record fails alone when the call runs, so it has no line.
    /// </summary>
    private async Task<PendingOperationChangePreview?> PreviewEntriesAsync(Guid userId, string operationId,
        JsonElement entries, CancellationToken ct)
    {
        if (entries.ValueKind != JsonValueKind.Array)
            return null;
        var records = await LoadEntryRecordsAsync(userId, entries, ct);
        var items = new List<PendingOperationItem>();
        foreach (var (entry, key) in entries.EnumerateArray().Zip(EntryKeys(entries)))
        {
            if (!records.Holds(entry))
                continue;
            if (AgentArgumentPreview.Build(operationId, entry, EntryTarget(entry, records), default)?.Items is not { Count: 1 } built)
                return null;
            items.Add(built[0] with
            {
                ItemId = key,
                Fields = built[0].Fields.Where(field => field.Field is not (HabitId or TagId or TemplateId))
                    .Select(field => NameLinks(field, entry, records) with { IsEditable = false }).ToList(),
                StateFingerprint = BindLinks(built[0].StateFingerprint, entry, records)
            });
        }
        return items.Count == 0 ? null
            : BuildPreview(operationId, items.Take(10).SelectMany(item => item.Fields).ToList(), items);
    }

    /// <summary>The preview of a restore: one line for each deleted record. A deleted record is outside the normal reads.</summary>
    private async Task<PendingOperationChangePreview?> PreviewRestoreAsync(Guid userId, string operationId,
        JsonElement arguments, CancellationToken ct)
    {
        var ids = DependencyIds(arguments, HabitIdsField, TagIds);
        List<PendingOperationItem> items = operationId == "restore_tags"
            ? [.. (await tagRepository.FindIgnoringFiltersAsync(tag => tag.UserId == userId && tag.IsDeleted && ids.Contains(tag.Id),
                cancellationToken: ct)).OrderBy(tag => tag.Name, StringComparer.Ordinal).Select(tag => Line(tag.Id, tag.Name, FingerprintTag(tag), null))]
            : [.. (await habitRepository.FindIgnoringFiltersAsync(habit => habit.UserId == userId && habit.IsDeleted && ids.Contains(habit.Id),
                cancellationToken: ct)).OrderBy(habit => habit.Title, StringComparer.Ordinal).Select(habit => Line(habit.Id, habit.Title, FingerprintHabit(habit), habit.Emoji))];
        return ids.Count == 0 || items.Count != ids.Count ? null
            : BuildPreview(operationId, items.Take(10).SelectMany(item => item.Fields).ToList(), items);

        static PendingOperationItem Line(Guid id, string name, string fingerprint, string? emoji) => new(id.ToString(), id, name,
            [new PendingOperationChange(id, name, "restore", null, null, "action", EntityEmoji: emoji)],
            fingerprint, RemovesData: false, EntityEmoji: emoji);
    }

    private const string HabitIdsField = "habit_ids";

    private async Task<EntryRecords> LoadEntryRecordsAsync(Guid userId, JsonElement entries, CancellationToken ct)
    {
        HashSet<Guid> Ids(params string[] fields) => entries.EnumerateArray()
            .Where(entry => entry.ValueKind == JsonValueKind.Object)
            .SelectMany(entry => DependencyIds(entry, fields)).ToHashSet();
        var habitIds = Ids([HabitId, .. ParentFields]);
        var goalIds = Ids(GoalIds);
        var tagIds = Ids(TagId, TagIds);
        var templateIds = Ids(TemplateId);
        var habits = habitIds.Count == 0 ? [] : await habitRepository.FindAsync(
            habit => habit.UserId == userId && habitIds.Contains(habit.Id),
            query => query.Include(habit => habit.Tags).Include(habit => habit.Goals).AsSplitQuery(), ct);
        var storedParentIds = habits.Select(habit => habit.ParentHabitId).OfType<Guid>().Where(id => !habitIds.Contains(id)).ToHashSet();
        var storedParents = storedParentIds.Count == 0 ? [] : await habitRepository.FindAsync(
            habit => habit.UserId == userId && storedParentIds.Contains(habit.Id), ct);
        var goals = goalIds.Count == 0 ? [] : await goalRepository.FindAsync(
            goal => goal.UserId == userId && goalIds.Contains(goal.Id), ct);
        var tags = tagIds.Count == 0 ? [] : await tagRepository.FindAsync(
            tag => tag.UserId == userId && tagIds.Contains(tag.Id), ct);
        var templates = templateIds.Count == 0 || templateRepository is null ? [] : await templateRepository.FindAsync(
            template => template.UserId == userId && templateIds.Contains(template.Id), ct);
        return new EntryRecords(habits.Concat(storedParents).ToDictionary(habit => habit.Id), goals.ToDictionary(goal => goal.Id),
            tags.ToDictionary(tag => tag.Id), templates.ToDictionary(template => template.Id));
    }

    private static AgentPreviewTarget? EntryTarget(JsonElement entry, EntryRecords records)
    {
        if (TryReadId(entry, HabitId, out var habitId))
            return TargetHabit(records.Habits[habitId], readsTags: true);
        if (TryReadId(entry, TagId, out var tagId))
            return TargetTag(records.Tags[tagId]);
        return TryReadId(entry, TemplateId, out var templateId) ? TargetTemplate(records.Templates[templateId]) : null;
    }

    private static bool NamesPlace(JsonElement arguments) => arguments.EnumerateObject()
        .Any(property => property.Name == ClearParent || ParentFields.Contains(property.Name, StringComparer.Ordinal));

    /// <summary>The values of an item with the name of the item that holds it now, so the card shows from where it moves.</summary>
    private async Task<IReadOnlyDictionary<string, string?>> WithPlaceAsync(IReadOnlyDictionary<string, string?> values, Habit habit, CancellationToken ct)
    {
        var place = habit.ParentHabitId is not { } parentId ? null
            : (await habitRepository.FindAsync(item => item.Id == parentId && item.UserId == habit.UserId, ct)).FirstOrDefault()?.Title;
        var result = values.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        foreach (var field in ParentFields.Append(ClearParent)) result[field] = place;
        return result;
    }

    private static PendingOperationChange NameLinks(PendingOperationChange field, JsonElement entry, EntryRecords records)
    {
        var habit = TryReadId(entry, HabitId, out var habitId) ? records.Habits[habitId] : null;
        var oldParent = habit?.ParentHabitId is { } parentId ? records.Habits[parentId].Title : null;
        if (ParentFields.Contains(field.Field, StringComparer.Ordinal))
            return field with { OldValue = oldParent, NewValue = TryReadId(entry, field.Field, out var newParentId) ? records.Habits[newParentId].Title : null };
        return field.Field switch
        {
            ClearParent => field with { OldValue = oldParent },
            GoalIds => field with
            {
                OldValue = habit is null || habit.Goals.Count == 0 ? null : Names(habit.Goals.Select(goal => goal.Title)),
                NewValue = Names(DependencyIds(entry, GoalIds).Select(id => records.Goals[id].Title))
            },
            TagIds => field with { NewValue = Names(DependencyIds(entry, TagIds).Select(id => records.Tags[id].Name)) },
            _ => field
        };

        static string Names(IEnumerable<string> names) => string.Join(", ", names.Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// Adds the links of an entry to its fingerprint: the parent, the goals and the tags that it names, and the links that
    /// the habit has now. A change of one of them after the preview makes the approval stale.
    /// </summary>
    private static string BindLinks(string fingerprint, JsonElement entry, EntryRecords records)
    {
        var states = DependencyIds(entry, ParentFields).Order().Select(id => FingerprintHabit(records.Habits[id]))
            .Concat(DependencyIds(entry, GoalIds).Order().Select(id => FingerprintGoal(records.Goals[id])))
            .Concat(DependencyIds(entry, TagIds).Order().Select(id => FingerprintTag(records.Tags[id]))).ToList();
        if (entry.TryGetProperty(GoalIds, out _) && TryReadId(entry, HabitId, out var habitId))
            states.AddRange(records.Habits[habitId].Goals.Select(goal => goal.Id.ToString()).Order(StringComparer.Ordinal));
        return states.Count == 0 ? fingerprint
            : AgentOperationFingerprint.Compute(fingerprint, JsonSerializer.Serialize(states));
    }

    /// <summary>
    /// The link fields of one entry of <c>bulk_update_habits</c>: its tags, its goals and its parent. They stand beside
    /// <c>updates</c>, so the rows of the changed fields do not hold them. Tags equal to the tags of the habit get no row.
    /// </summary>
    private static List<PendingOperationChange> LinkChanges(Habit habit, JsonElement entry, EntryRecords records) =>
        [.. entry.EnumerateObject()
            .Where(property => property.Name is TagIds or GoalIds or ParentHabitId
                    && property.Value.ValueKind is JsonValueKind.Array or JsonValueKind.String
                || property.Name == ClearParent && property.Value.ValueKind == JsonValueKind.True)
            .Where(property => property.Name != TagIds || !DependencyIds(entry, TagIds).SetEquals(habit.Tags.Select(tag => tag.Id)))
            .Select(property => NameLinks(new PendingOperationChange(habit.Id, habit.Title, property.Name,
                property.Name == TagIds ? FormatTags(habit) : null, AgentArgumentPreview.FormatValue(property.Value),
                AgentArgumentPreview.ResolveValueType(property.Name, property.Value), property.Value.Clone(), IsEditable: false), entry, records))];

    /// <summary>Adds the rows of the links to the fields of one habit, and returns the fingerprint that holds them.</summary>
    private static string AddLinks(List<PendingOperationChange> fields, Habit habit, JsonElement entries,
        EntryRecords? records, string fingerprint)
    {
        if (records is null)
            return fingerprint;
        var entry = EntryOf(entries, habit.Id);
        fields.AddRange(LinkChanges(habit, entry, records));
        return BindLinks(fingerprint, entry, records);
    }

    private static JsonElement EntryOf(JsonElement entries, Guid habitId) => entries.EnumerateArray()
        .First(entry => TryReadId(entry, HabitId, out var id) && id == habitId);

    private static bool HasLinks(JsonElement entries) => entries.ValueKind == JsonValueKind.Array && entries.EnumerateArray()
        .Any(entry => entry.ValueKind == JsonValueKind.Object
            && new[] { TagIds, GoalIds, ParentHabitId, ClearParent }.Any(field => entry.TryGetProperty(field, out _)));

    /// <summary>
    /// The id of the line of each entry: the record that it changes, or its position when it creates one. One habit can have
    /// two entries with different dates, so a later entry of the same record also holds its number.
    /// </summary>
    internal static IReadOnlyList<string> EntryKeys(JsonElement entries)
    {
        var keys = new List<string>();
        var counts = new Dictionary<Guid, int>();
        foreach (var entry in entries.EnumerateArray())
        {
            if (!TryReadId(entry, HabitId, out var id) && !TryReadId(entry, TagId, out id) && !TryReadId(entry, TemplateId, out id))
            {
                keys.Add(keys.Count.ToString(CultureInfo.InvariantCulture));
                continue;
            }
            var number = counts[id] = counts.GetValueOrDefault(id) + 1;
            keys.Add(number == 1 ? id.ToString() : string.Create(CultureInfo.InvariantCulture, $"{id}:{number}"));
        }
        return keys;
    }

    /// <summary>The array of a call that changes many records with one entry for each, or null for the form of one record.</summary>
    internal static string? EntriesField(string operationId, JsonElement arguments) => EntryArrays.GetValueOrDefault(operationId) is { } field
        && arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty(field, out var entries)
        && entries.ValueKind == JsonValueKind.Array ? field : null;

    private static readonly Dictionary<string, string> EntryArrays = new(StringComparer.Ordinal)
    {
        ["unlog_habit"] = "items",
        ["undo_skip_habit"] = "items",
        ["duplicate_habit"] = "items",
        ["update_checklist"] = "items",
        ["link_goals_to_habit"] = "items",
        ["move_habit"] = "items",
        ["move_habit_parent"] = "items",
        ["create_tag"] = "items",
        ["update_tag"] = "items",
        ["create_checklist_template"] = "templates",
        ["update_checklist_template"] = "templates"
    };
}
