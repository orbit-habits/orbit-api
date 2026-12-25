using System.Text.Json;
using System.Text.Json.Nodes;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat;

/// <summary>How a write tool holds many records in one call: objects in <c>Field</c>, or ids in <c>Field</c>.</summary>
public enum ArrayShape
{
    Items,
    Ids
}

/// <summary>
/// The array form of a write tool. <see cref="Field"/> is the argument that holds the records, <see cref="Singles"/> the single-call
/// arguments that become one entry, and <see cref="SingleId"/> the single-call argument that becomes one id of an
/// <see cref="ArrayShape.Ids"/> form.
/// </summary>
public sealed record ArrayForm(string Field, ArrayShape Shape, IReadOnlyList<string> Singles, string? SingleId = null);

/// <summary>The merge of the write calls of one change set: each joined call by the id of its first call, and the calls that joined it.</summary>
public sealed record WriteMerge(IReadOnlyDictionary<string, AiToolCall> Joined, IReadOnlyList<string> Absorbed);

/// <summary>
/// The array form of each write tool that can hold many records, and the one merge of the calls of one tool into one array call.
/// The merge ignores the values of the records. Two calls join when their other arguments are equal, no record repeats with other
/// values, and the call holds at most <see cref="ChatTurnLimits.MaxItemsPerKind"/> records.
/// A habit creation joins no other call: <c>bulk_create_habits</c> holds many habits already.
/// </summary>
public static class WriteArrayForms
{
    private static readonly string[] KeyFields = ["habit_id", "goal_id", "tag_id", "template_id"];

    private static ArrayForm Items(string field, params string[] singles) => new(field, ArrayShape.Items, singles);

    private static ArrayForm Ids(string field, string? single) => new(field, ArrayShape.Ids, [], single);

    private static readonly IReadOnlyDictionary<string, ArrayForm> Forms = new Dictionary<string, ArrayForm>(StringComparer.Ordinal)
    {
        ["move_habit_parent"] = Items("items", "habit_id", "parent_id"),
        ["unlog_habit"] = Items("items", "habit_id", "date"),
        ["undo_skip_habit"] = Items("items", "habit_id", "skip_id"),
        ["duplicate_habit"] = Items("items", "habit_id"),
        ["link_goals_to_habit"] = Items("items", "habit_id", "goal_ids"),
        ["update_checklist"] = Items("items", "habit_id", "item_to_add", "checklist_items"),
        ["bulk_reschedule_habits"] = Items("items"),
        ["create_goal"] = Items("items", "title", "description", "target_value", "unit", "deadline", "goal_type", "habit_ids"),
        ["update_goal"] = Items("items", "goal_id", "title", "description", "target_value", "unit", "deadline", "clear_fields"),
        ["update_goal_status"] = Items("items", "goal_id", "status"),
        ["update_goal_progress"] = Items("items", "goal_id", "current_value", "note"),
        ["delete_goal"] = Items("items", "goal_id"),
        ["create_tag"] = Items("items", "name", "color"),
        ["update_tag"] = Items("items", "tag_id", "name", "color"),
        ["delete_tag"] = Items("items", "tag_id"),
        ["create_checklist_template"] = Items("templates", "name", "items"),
        ["update_checklist_template"] = Items("templates", "template_id", "name", "items"),
        ["delete_checklist_template"] = Items("templates", "template_id"),
        ["reorder_habits"] = Items("positions"),
        ["reorder_goals"] = Items("positions"),
        ["bulk_update_habits"] = Items("items"),
        ["assign_tags"] = Ids("habit_ids", "habit_id"),
        ["restore_habits"] = Ids("habit_ids", null),
        ["restore_tags"] = Ids("tag_ids", null),
        ["delete_notifications"] = Ids("notification_ids", "notification_id"),
        ["update_notifications"] = Ids("notification_ids", "notification_id"),
        ["manage_calendar_sync"] = Ids("suggestion_ids", "suggestion_id"),
        ["manage_api_keys"] = Ids("key_ids", "key_id"),
        ["link_habits_to_goal"] = Ids("habit_ids", null),
        ["bulk_delete_habits"] = Ids("habit_ids", null),
        ["bulk_skip_habits"] = Ids("habit_ids", null),
        ["bulk_log_habits"] = Ids("habit_ids", null),
        ["bulk_update_habit_emojis"] = Ids("habit_ids", null)
    };

    public static ArrayForm? Of(string tool) => Forms.GetValueOrDefault(tool);

    /// <summary>
    /// Joins the calls of one tool into one array call, in the order of the first call of each tool. An array form holds its other
    /// arguments one time, so the calls with other shared arguments give one array call for each distinct set of them. A log or a skip is
    /// the exception: its array form takes a date for each habit, so the dates join too. A call that repeats a record with other
    /// values, or that goes over the cap, stays out.
    /// </summary>
    public static WriteMerge Merge(IReadOnlyList<AiToolCall> calls)
    {
        var joinedCalls = new Dictionary<string, AiToolCall>(StringComparer.Ordinal);
        var absorbed = new List<string>();
        foreach (var kind in calls.Where(call => Forms.ContainsKey(call.Name)).GroupBy(call => call.Name, StringComparer.Ordinal))
        {
            var form = Forms[kind.Key];
            var groups = new List<Group>();
            foreach (var (call, parsed) in kind.Select(call => (call, Read(call, form))).Where(entry => entry.Item2 is not null))
            {
                var group = groups.Find(other => JsonNode.DeepEquals(other.Shared, parsed!.Shared));
                if (group is null)
                    groups.Add(group = new Group(parsed!.Shared, [], []));
                if (TryAdd(group.Entries, parsed!.Entries, form.Shape))
                    group.Calls.Add(call);
            }
            foreach (var group in JoinDates(kind.Key, groups).Where(group => group.Calls.Count > 1))
            {
                joinedCalls[group.Calls[0].Id] = group.Calls[0] with { Args = Arguments(group, form) };
                absorbed.AddRange(group.Calls.Skip(1).Select(call => call.Id));
            }
        }
        return new WriteMerge(joinedCalls, absorbed);
    }

    /// <summary>The calls of one kind with equal shared arguments, and the records of all of them.</summary>
    private sealed record Group(JsonObject Shared, List<JsonNode> Entries, List<AiToolCall> Calls)
    {
        /// <summary>The field that holds the records when it is not the field of the form.</summary>
        internal string? Field { get; init; }
    }

    private static JsonElement Arguments(Group group, ArrayForm form)
    {
        var arguments = (JsonObject)group.Shared.DeepClone();
        IEnumerable<JsonNode> entries = form.Shape == ArrayShape.Ids && group.Field is null
            ? group.Entries.OrderBy(entry => entry.GetValue<string>(), StringComparer.Ordinal)
            : group.Entries;
        arguments[group.Field ?? form.Field] = new JsonArray([.. entries]);
        return JsonSerializer.SerializeToElement(arguments);
    }

    /// <summary>
    /// The groups of a log or a skip with a date for each group, as one group with a date for each habit. A group with no date, with a habit
    /// name in place of an id, or with another argument stays apart.
    /// </summary>
    private static List<Group> JoinDates(string kind, List<Group> groups)
    {
        if (kind is not ("bulk_log_habits" or "bulk_skip_habits"))
            return groups;
        var dated = groups.Where(group => group.Shared.Count == 1 && TextOf(group.Shared, "date") is not null
            && group.Entries.TrueForAll(entry => Guid.TryParse(entry.GetValue<string>(), out _))).ToList();
        if (dated.Count < 2 || dated.Sum(group => group.Entries.Count) > ChatTurnLimits.MaxItemsPerKind)
            return groups;
        var items = dated.SelectMany(group => group.Entries.Select(entry => (JsonNode)new JsonObject
        {
            ["habit_id"] = entry.DeepClone(),
            ["date"] = TextOf(group.Shared, "date")
        })).ToList();
        return [new Group([], items, [.. dated.SelectMany(group => group.Calls)]) { Field = BulkItemsArgument.StoredName }, .. groups.Except(dated)];
    }

    private sealed record Parsed(JsonObject Shared, List<JsonNode> Entries);

    private static bool TryAdd(List<JsonNode> entries, List<JsonNode> added, ArrayShape shape)
    {
        var fresh = new List<JsonNode>();
        foreach (var entry in added)
        {
            var key = KeyOf(entry, shape);
            var existing = key is null ? null : entries.Concat(fresh).FirstOrDefault(other => KeyOf(other, shape) == key);
            if (existing is null)
                fresh.Add(entry);
            else if (!JsonNode.DeepEquals(existing, entry))
                return false;
        }
        if (entries.Count + fresh.Count > ChatTurnLimits.MaxItemsPerKind)
            return false;
        entries.AddRange(fresh);
        return true;
    }

    /// <summary>
    /// The record that an entry names. Two texts added to one checklist are two records, so both join and neither replaces the other.
    /// </summary>
    private static string? KeyOf(JsonNode entry, ArrayShape shape)
    {
        if (shape == ArrayShape.Ids)
            return entry is JsonValue value && value.TryGetValue<string>(out var id) ? id : null;
        if (entry is not JsonObject item)
            return null;
        var record = KeyFields.Select(name => TextOf(item, name)).FirstOrDefault(text => text is not null);
        return record is not null && TextOf(item, "item_to_add") is { } added ? $"{record}:{added}" : record;
    }

    private static string? TextOf(JsonObject item, string name) =>
        item[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static Parsed? Read(AiToolCall call, ArrayForm form)
    {
        if (call.Args.ValueKind != JsonValueKind.Object)
            return null;
        var args = JsonNode.Parse(call.Args.GetRawText())!.AsObject();
        foreach (var name in args.Where(property => property.Value is null).Select(property => property.Key).ToArray())
            args.Remove(name);
        var entries = new List<JsonNode>();
        if (args.Remove(form.Field, out var listed) && listed is JsonArray array)
            entries.AddRange(array.Where(entry => entry is not null).Select(entry => entry!.DeepClone()));
        else if (listed is not null)
            return null;
        if (call.Name == "bulk_update_habits" && args["filter"] is JsonObject filter && args["updates"] is JsonObject updates)
        {
            if (filter.Count != 1 || filter["habit_ids"] is not JsonArray ids)
                return null;
            entries.AddRange(ids.Select(id => (JsonNode)new JsonObject { ["habit_id"] = id!.DeepClone(), ["updates"] = updates.DeepClone() }));
            args.Remove("filter");
            args.Remove("updates");
        }
        else if (form.SingleId is not null && args.Remove(form.SingleId, out var single))
            entries.Add(single!);
        else if (form.Singles.Count > 0)
        {
            var item = new JsonObject();
            foreach (var name in form.Singles.Where(args.ContainsKey))
            {
                args.Remove(name, out var value);
                item[name] = value;
            }
            if (item.Count > 0)
            {
                if (KeyFields.Any(form.Singles.Contains) && KeyOf(item, ArrayShape.Items) is null)
                    return null;
                entries.Add(item);
            }
        }
        if (entries.Count == 0 || form.Shape == ArrayShape.Ids && entries.Any(entry => KeyOf(entry, ArrayShape.Ids) is null))
            return null;
        return new Parsed(args, entries);
    }
}
