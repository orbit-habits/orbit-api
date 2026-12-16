using System.Text.Json;
using System.Text.Json.Nodes;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat;

/// <summary>How a write kind holds many records in one call: objects in <c>Field</c>, ids in <c>Field</c>, or the habit creation merge.</summary>
public enum ArrayShape
{
    Items,
    Ids,
    Created
}

/// <summary>
/// The array form of a write tool. <see cref="Target"/> is the tool that runs the joined call, <see cref="Field"/> the argument that
/// holds the records, <see cref="Singles"/> the single-call arguments that become one entry, and <see cref="SingleId"/> the single-call
/// argument that becomes one id of an <see cref="ArrayShape.Ids"/> form.
/// </summary>
public sealed record ArrayForm(string Target, string Field, ArrayShape Shape,
    IReadOnlyList<(string Single, string Item)> Singles, string? SingleId = null);

/// <summary>A call that cannot join its kind: the typed code, the tool to call and the argument that holds the records.</summary>
public sealed record WriteRefusal(string Code, string Target, string Field);

/// <summary>The merge of the write calls of one round: each joined call by the id of its first call, the calls that joined it, and the calls that cannot join.</summary>
public sealed record WriteMerge(IReadOnlyDictionary<string, AiToolCall> Joined, IReadOnlyList<string> Absorbed,
    IReadOnlyDictionary<string, WriteRefusal> Refused);

/// <summary>
/// The array form of each write tool, and the one merge of same-kind write calls into one array call. A kind is the target
/// tool of the form. The merge ignores the values of the records. Two calls join when their other arguments are equal, no record
/// repeats with other values, and the call holds at most <see cref="ChatTurnLimits.MaxItemsPerKind"/> records.
/// The habit creation kind joins in <c>CoalesceCreateCalls</c>, so it has a row for the guard only.
/// </summary>
public static class WriteArrayForms
{
    public const string CannotJoin = "cannot_join_kind";
    public const string TooManyItems = "too_many_items";

    private static readonly string[] KeyFields = ["habit_id", "goal_id", "tag_id", "template_id"];
    private static readonly string[] UpdateItemLevel = ["habit_id", "tag_ids", "goal_ids", "parent_habit_id", "clear_parent"];

    private static ArrayForm Items(string tool, string field, params string[] fields) =>
        new(tool, field, ArrayShape.Items, [.. fields.Select(name => (name, name))]);

    private static ArrayForm Ids(string target, string field, string? single) => new(target, field, ArrayShape.Ids, [], single);

    private static readonly IReadOnlyDictionary<string, ArrayForm> Forms = new Dictionary<string, ArrayForm>(StringComparer.Ordinal)
    {
        ["move_habit_parent"] = Items("move_habit_parent", "items", "habit_id", "parent_id"),
        ["move_habit"] = new("move_habit_parent", "items", ArrayShape.Items, [("habit_id", "habit_id"), ("new_parent_id", "parent_id")]),
        ["unlog_habit"] = Items("unlog_habit", "items", "habit_id", "date"),
        ["undo_skip_habit"] = Items("undo_skip_habit", "items", "habit_id", "skip_id"),
        ["duplicate_habit"] = Items("duplicate_habit", "items", "habit_id"),
        ["link_goals_to_habit"] = Items("link_goals_to_habit", "items", "habit_id", "goal_ids"),
        ["update_checklist"] = Items("update_checklist", "items", "habit_id", "item_to_add", "checklist_items"),
        ["bulk_reschedule_habits"] = Items("bulk_reschedule_habits", "items"),
        ["create_goal"] = Items("create_goal", "items", "title", "description", "target_value", "unit", "deadline", "goal_type", "habit_ids"),
        ["update_goal"] = Items("update_goal", "items", "goal_id", "title", "description", "target_value", "unit", "deadline", "clear_fields"),
        ["update_goal_status"] = Items("update_goal_status", "items", "goal_id", "status"),
        ["update_goal_progress"] = Items("update_goal_progress", "items", "goal_id", "current_value", "note"),
        ["delete_goal"] = Items("delete_goal", "items", "goal_id"),
        ["create_tag"] = Items("create_tag", "items", "name", "color"),
        ["update_tag"] = Items("update_tag", "items", "tag_id", "name", "color"),
        ["delete_tag"] = Items("delete_tag", "items", "tag_id"),
        ["create_checklist_template"] = Items("create_checklist_template", "templates", "name", "items"),
        ["update_checklist_template"] = Items("update_checklist_template", "templates", "template_id", "name", "items"),
        ["delete_checklist_template"] = Items("delete_checklist_template", "templates", "template_id"),
        ["reorder_habits"] = Items("reorder_habits", "positions"),
        ["reorder_goals"] = Items("reorder_goals", "positions"),
        ["update_habit"] = Items("bulk_update_habits", "items"),
        ["bulk_update_habits"] = Items("bulk_update_habits", "items"),
        ["assign_tags"] = Ids("assign_tags", "habit_ids", "habit_id"),
        ["restore_habits"] = Ids("restore_habits", "habit_ids", null),
        ["restore_tags"] = Ids("restore_tags", "tag_ids", null),
        ["delete_notifications"] = Ids("delete_notifications", "notification_ids", "notification_id"),
        ["update_notifications"] = Ids("update_notifications", "notification_ids", "notification_id"),
        ["manage_calendar_sync"] = Ids("manage_calendar_sync", "suggestion_ids", "suggestion_id"),
        ["manage_api_keys"] = Ids("manage_api_keys", "key_ids", "key_id"),
        ["link_habits_to_goal"] = Ids("link_habits_to_goal", "habit_ids", null),
        ["delete_habit"] = Ids("bulk_delete_habits", "habit_ids", "habit_id"),
        ["bulk_delete_habits"] = Ids("bulk_delete_habits", "habit_ids", null),
        ["skip_habit"] = Ids("bulk_skip_habits", "habit_ids", "habit_id"),
        ["bulk_skip_habits"] = Ids("bulk_skip_habits", "habit_ids", null),
        ["log_habit"] = Ids("bulk_log_habits", "habit_ids", "habit_id"),
        ["bulk_log_habits"] = Ids("bulk_log_habits", "habit_ids", null),
        ["bulk_update_habit_emojis"] = Ids("bulk_update_habit_emojis", "habit_ids", null),
        ["create_habit"] = new("bulk_create_habits", "habits", ArrayShape.Created, []),
        ["create_sub_habit"] = new("bulk_create_habits", "habits", ArrayShape.Created, []),
        ["bulk_create_habits"] = new("bulk_create_habits", "habits", ArrayShape.Created, [])
    };

    /// <summary>The write tools that have an array form.</summary>
    public static IEnumerable<string> Tools => Forms.Keys;

    public static ArrayForm? Of(string tool) => Forms.GetValueOrDefault(tool);

    /// <summary>The kind of a write tool: the tool that runs its array form, or the tool itself when it has none.</summary>
    public static string KindOf(string tool) => Of(tool)?.Target ?? tool;

    /// <summary>True when the call names at least one record, so it can join the array call of its kind.</summary>
    public static bool IsListable(AiToolCall call) => Of(call.Name) is { Shape: not ArrayShape.Created } form && Read(call, form) is not null;

    /// <summary>
    /// Joins the calls of one kind into one array call, in the order of the first call of each kind. An array form holds its other
    /// arguments one time, so the calls with other shared arguments give one array call for each distinct set of them. A log or a skip is
    /// the exception: its array form takes a date for each habit, so the dates join too. A call that repeats a record with other
    /// values, or that goes over the cap, gets a refusal and stays out. A kind whose target tool <paramref name="hasTool"/> does
    /// not know stays as it is.
    /// </summary>
    public static WriteMerge Merge(IReadOnlyList<AiToolCall> calls, Func<string, bool>? hasTool = null)
    {
        var joinedCalls = new Dictionary<string, AiToolCall>(StringComparer.Ordinal);
        var absorbed = new List<string>();
        var refused = new Dictionary<string, WriteRefusal>(StringComparer.Ordinal);
        foreach (var kind in calls.Where(call => Of(call.Name) is { Shape: not ArrayShape.Created })
            .GroupBy(call => Of(call.Name)!.Target, StringComparer.Ordinal).Where(kind => hasTool?.Invoke(kind.Key) != false))
        {
            var form = Of(kind.First().Name)!;
            var groups = new List<Group>();
            foreach (var (call, parsed) in kind.Select(call => (call, Read(call, Of(call.Name)!))).Where(entry => entry.Item2 is not null))
            {
                var group = groups.Find(other => JsonNode.DeepEquals(other.Shared, parsed!.Shared));
                if (group is null)
                    groups.Add(group = new Group(parsed!.Shared, [], []));
                if (TryAdd(group.Entries, parsed!.Entries, form.Shape, out var tooMany))
                    group.Calls.Add(call);
                else
                    refused[call.Id] = new WriteRefusal(tooMany ? TooManyItems : CannotJoin, kind.Key, form.Field);
            }
            foreach (var group in JoinDates(kind.Key, groups).Where(group => group.Calls.Count > 1))
            {
                joinedCalls[group.Calls[0].Id] = group.Calls[0] with { Name = kind.Key, Args = Arguments(group, form) };
                absorbed.AddRange(group.Calls.Skip(1).Select(call => call.Id));
            }
        }
        return new WriteMerge(joinedCalls, absorbed, refused);
    }

    /// <summary>
    /// The call without the records that a held call of its kind already holds: the same record, the same other arguments and
    /// the same values. Each such record counts one time. An undone completion with no date is the one of <paramref name="today"/>.
    /// A record that a held call holds with other values stays, because that is another change. The result is <c>null</c> when
    /// no record is left, and the call itself when it is not listable.
    /// </summary>
    public static AiToolCall? WithoutHeld(AiToolCall call, IReadOnlyList<AiToolCall> held, string today)
    {
        if (Of(call.Name) is not { Shape: not ArrayShape.Created } form || Read(call, form) is not { } parsed)
            return call;
        var same = new HashSet<string>(StringComparer.Ordinal);
        foreach (var other in held)
            if (Of(other.Name) is { Shape: not ArrayShape.Created } otherForm && otherForm.Target == form.Target
                && Read(other, otherForm) is { } kept && JsonNode.DeepEquals(kept.Shared, parsed.Shared))
                same.UnionWith(kept.Entries.Select(entry => Identity(form, entry, today)));
        var fresh = parsed.Entries.Where(entry => !same.Contains(Identity(form, entry, today))).ToList();
        if (fresh.Count == parsed.Entries.Count)
            return call;
        return fresh.Count == 0 ? null : call with { Name = form.Target, Args = Arguments(new Group(parsed.Shared, fresh, [call]), form) };
    }

    /// <summary>The record and the values of an entry as text, whatever the order of its fields.</summary>
    private static string Identity(ArrayForm form, JsonNode entry, string today)
    {
        if (entry is not JsonObject item)
            return entry.ToJsonString();
        var fields = item.ToDictionary(property => property.Key, property => property.Value);
        if (form.Target == "unlog_habit" && !fields.ContainsKey("date"))
            fields["date"] = JsonValue.Create(today);
        return string.Join(',', fields.OrderBy(field => field.Key, StringComparer.Ordinal)
            .Select(field => $"{field.Key}:{field.Value?.ToJsonString()}"));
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

    private static bool TryAdd(List<JsonNode> entries, List<JsonNode> added, ArrayShape shape, out bool tooMany)
    {
        tooMany = false;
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
        {
            tooMany = true;
            return false;
        }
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
        else if (call.Name == "update_habit" && args["habit_id"] is not null)
        {
            var item = new JsonObject();
            foreach (var name in UpdateItemLevel.Where(name => args.ContainsKey(name)))
            {
                args.Remove(name, out var value);
                item[name] = value;
            }
            item["updates"] = args.DeepClone();
            args.Clear();
            entries.Add(item);
        }
        else if (form.SingleId is not null && args.Remove(form.SingleId, out var single))
            entries.Add(single!);
        else if (form.Singles.Count > 0)
        {
            var item = new JsonObject();
            foreach (var (name, itemName) in form.Singles.Where(pair => args.ContainsKey(pair.Single)))
            {
                args.Remove(name, out var value);
                item[itemName] = value;
            }
            if (item.Count > 0)
            {
                if (KeyFields.Any(key => form.Singles.Any(pair => pair.Item == key)) && KeyOf(item, ArrayShape.Items) is null)
                    return null;
                entries.Add(item);
            }
        }
        if (entries.Count == 0 || form.Shape == ArrayShape.Ids && entries.Any(entry => KeyOf(entry, ArrayShape.Ids) is null))
            return null;
        return new Parsed(args, entries);
    }
}
