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
        ["update_checklist"] = Items("update_checklist", "items", "habit_id", "checklist_items"),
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
        ["manage_api_keys"] = Ids("manage_api_keys", "ids", "key_id"),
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
    /// Joins the calls of one kind into one array call, in the order of the first call of each kind. A call that cannot join gets a refusal
    /// and stays out of the joined call. A kind whose target tool <paramref name="hasTool"/> does not know stays as it is.
    /// </summary>
    public static WriteMerge Merge(IReadOnlyList<AiToolCall> calls, Func<string, bool>? hasTool = null)
    {
        var joinedCalls = new Dictionary<string, AiToolCall>(StringComparer.Ordinal);
        var absorbed = new List<string>();
        var refused = new Dictionary<string, WriteRefusal>(StringComparer.Ordinal);
        foreach (var kind in calls.Where(call => Of(call.Name) is { Shape: not ArrayShape.Created })
            .GroupBy(call => Of(call.Name)!.Target, StringComparer.Ordinal).Where(kind => hasTool?.Invoke(kind.Key) != false))
        {
            var read = kind.Select(call => (Call: call, Form: Of(call.Name)!, Read: Read(call, Of(call.Name)!)))
                .Where(entry => entry.Read is not null).ToList();
            if (read.Count < 2)
                continue;
            var field = read[0].Form.Field;
            var shape = read[0].Form.Shape;
            var shared = read[0].Read!.Shared;
            var entries = new List<JsonNode>();
            var joined = new List<AiToolCall>();
            foreach (var (call, _, parsed) in read)
            {
                var tooMany = false;
                if (!JsonNode.DeepEquals(parsed!.Shared, shared) || !TryAdd(entries, parsed.Entries, shape, out tooMany))
                {
                    refused[call.Id] = new WriteRefusal(tooMany ? TooManyItems : CannotJoin, kind.Key, field);
                    continue;
                }
                joined.Add(call);
            }
            if (joined.Count < 2)
                continue;
            var arguments = (JsonObject)shared.DeepClone();
            if (shape == ArrayShape.Ids)
                entries = [.. entries.OrderBy(entry => entry.GetValue<string>(), StringComparer.Ordinal)];
            arguments[field] = new JsonArray([.. entries]);
            joinedCalls[joined[0].Id] = joined[0] with { Name = kind.Key, Args = JsonSerializer.SerializeToElement(arguments) };
            absorbed.AddRange(joined.Skip(1).Select(call => call.Id));
        }
        return new WriteMerge(joinedCalls, absorbed, refused);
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

    private static string? KeyOf(JsonNode entry, ArrayShape shape)
    {
        if (shape == ArrayShape.Ids)
            return entry is JsonValue value && value.TryGetValue<string>(out var id) ? id : null;
        return entry is JsonObject item
            ? KeyFields.Select(name => item[name] is JsonValue key && key.TryGetValue<string>(out var text) ? text : null)
                .FirstOrDefault(text => text is not null)
            : null;
    }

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
