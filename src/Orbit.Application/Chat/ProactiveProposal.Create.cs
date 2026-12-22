using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Orbit.Domain.Models;
using Orbit.Application.Common;

namespace Orbit.Application.Chat;

public static partial class ProactiveProposal
{
    private static string? FieldInstruction(string field) => field switch
    {
        "reminder_enabled" => "For a timed OneTime task without a reminder preference, set true and mark reminder_enabled and reminder_times in suggested_fields; preserve explicit false.",
        "reminder_times" => $"Minutes before due_time; suggest [{AppConstants.DefaultReminderMinutes}] with reminder_enabled=true, marking both in suggested_fields. Prescribed times use scheduled_reminders.",
        "parent_habit_id" => "Set a fitting offer_account_facts.Habits ID; mark parent_habit_id in suggested_fields. Resolve ambiguity in preview; leave the bulk parent unset.",
        "goal_ids" => "Set matching offer_account_facts.ActiveGoals IDs; mark unrequested goal_ids in suggested_fields. Preserve links; never requery or create equivalent goals.",
        _ => null
    };

    internal static AiToolCall CompleteCreateReminder(AiToolCall call, AgentClientContext? client)
    {
        if (!Enabled(client)
            || call.Name is not ("create_habit" or "bulk_create_habits") || call.Args.ValueKind != JsonValueKind.Object)
            return call;
        var root = JsonNode.Parse(call.Args.GetRawText())!.AsObject();
        if (call.Name == "bulk_create_habits" && root["habits"] is JsonArray habits)
        {
            foreach (var item in habits.OfType<JsonObject>()) CompleteReminderNode(item);
        }
        else CompleteReminderNode(root);
        return call with { Args = JsonSerializer.SerializeToElement(root) };
    }

    private static void CompleteReminderNode(JsonObject node)
    {
        if (node["sub_habits"] is JsonArray children)
            foreach (var child in children.OfType<JsonObject>()) CompleteReminderNode(child);
        if (node["habit_id"] is not null || node["frequency_unit"]?.ToString() != "OneTime"
            || !DateOnly.TryParseExact(node["due_date"]?.ToString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
            || !TimeOnly.TryParseExact(node["due_time"]?.ToString(), ["HH:mm", "HH:mm:ss"], CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
            || ReminderFields.Any(field => HasValue(node[field]))
            || node[Argument] is not (null or JsonArray or JsonObject)) return;
        if (node[Argument] is JsonObject values)
        {
            if (ReminderFields.Any(field => HasValue(values[field]))) return;
            values["reminder_enabled"] = true;
            values["reminder_times"] = new JsonArray(AppConstants.DefaultReminderMinutes);
            return;
        }
        if (node[Argument] is not JsonArray names)
        {
            names = new JsonArray();
            node[Argument] = names;
        }
        node["reminder_enabled"] = true;
        node["reminder_times"] = new JsonArray(AppConstants.DefaultReminderMinutes);
        foreach (var field in new[] { "reminder_enabled", "reminder_times" })
            if (!names.Any(name => name?.ToString() == field)) names.Add(field);
    }

    private static readonly string[] ScheduleFields = ["frequency_unit", "frequency_quantity"];
    private static readonly string[] ImageFields = [.. ScheduleFields, "due_date", "due_time"];

    /// <summary>
    /// The server, not the model, decides that a stated schedule is requested. A habit write keeps the schedule fields
    /// whose values the message states, and each message that asks for a repetition, such as daily, keeps the frequency.
    /// It also keeps a clock time that the message writes, such as 21:00, and a create keeps a time inside a part of the day that the message names, such as morning.
    /// The image of a message holds the date, the time and the frequency of a create, so with <paramref name="hasImage"/> they are requested too.
    /// A create of one habit keeps the reminder that the message asks for, and its minutes when the message says how long before.
    /// </summary>
    internal static AiToolCall KeepRequestedSchedule(AiToolCall call, string message, int createdHabits = 1, bool hasImage = false)
    {
        if (call.Name is not ("create_habit" or "create_sub_habit" or "bulk_create_habits" or "update_habit" or "bulk_update_habits")
            || call.Args.ValueKind != JsonValueKind.Object)
            return call;
        var repeated = Validators.HabitProposalValidator.RequestsRepetition(message)
            || Validators.HabitProposalValidator.RequestsRepetition(HabitNameMatcher.Normalize(message));
        var root = JsonNode.Parse(call.Args.GetRawText())!.AsObject();
        var creates = call.Name is not ("update_habit" or "bulk_update_habits");
        var parts = creates ? StatedTimeOfDay.Named(message) : [];
        var changed = createdHabits == 1 && FillStatedTime(root, call.Name, message, parts);
        changed |= createdHabits == 1 && creates && FillNamedWeekdays(root, call.Name, message);
        changed |= !creates && StatesOnlyATime(message) && RemoveDefaultReminder(root);
        string[] schedule = creates && hasImage ? ImageFields : repeated ? ScheduleFields : [];
        string[] requested = creates && createdHabits == 1 ? [.. schedule, .. AskedReminder(message)] : schedule;
        changed |= KeepScheduleNode(root, message, creates, requested, parts);
        return changed ? call with { Args = JsonSerializer.SerializeToElement(root) } : call;
    }

    /// <summary>
    /// Prepares the write calls of one model round before they run. The stated time comes first, so a OneTime task that
    /// takes it also takes the default reminder.
    /// </summary>
    internal static AiToolCall[] PrepareRound(IReadOnlyCollection<AiToolCall> round, string message, AgentClientContext? client,
        bool hasImage = false)
    {
        var createdHabits = CreatedHabits(round);
        return [.. round.Select(call => CompleteCreateReminder(KeepRequestedSchedule(call, message, createdHabits, hasImage), client))];
    }

    /// <summary>The number of habits that the create calls of one model round hold.</summary>
    internal static int CreatedHabits(IEnumerable<AiToolCall> calls) => calls.Sum(call => call.Name switch
    {
        "create_habit" or "create_sub_habit" => 1,
        "bulk_create_habits" when call.Args.ValueKind == JsonValueKind.Object && call.Args.TryGetProperty("habits", out var habits)
            && habits.ValueKind == JsonValueKind.Array => habits.GetArrayLength(),
        _ => 0
    });

    /// <summary>A habit that holds one of these fields already has a time, a reminder, sub-habits or a stored habit.</summary>
    private static string[] TimedFields =>
    [
        "due_time", "due_end_time", "reminder_times", "scheduled_reminders", "relative_reminders", "repeat_reminder",
        "sub_habits", "habit_id"
    ];

    private static string[] UntimedFlags => ["is_general", "reminder_enabled"];

    /// <summary>
    /// A create of one new habit whose message names one part of the day and states no clock time takes the usual time of that
    /// part when the model sent no time.
    /// </summary>
    private static bool FillStatedTime(JsonObject root, string operation, string message,
        IReadOnlyList<StatedTimeOfDay.Part> parts)
    {
        if (parts is not [var part] || StatedTimeOfDay.StatesTimeNumber(message)) return false;
        var habit = operation != "bulk_create_habits" ? root
            : root["habits"] is JsonArray { Count: 1 } habits ? habits[0] as JsonObject : null;
        if (habit is null) return false;
        var suggested = habit[Argument] is JsonArray offered ? offered.Select(name => name?.ToString()).ToHashSet() : new HashSet<string?>();
        if (TimedFields.Any(field => HasValue(habit[field]) && !IsOnlySuggestedReminder(field, suggested))
            || UntimedFlags.Any(flag => habit[flag]?.GetValueKind() == JsonValueKind.True && !IsOnlySuggestedReminder(flag, suggested))) return false;
        habit["due_time"] = string.Create(CultureInfo.InvariantCulture, $"{part.Usual:HH:mm}");
        return true;
    }

    /// <summary>
    /// A reminder that the model only offers in <c>suggested_fields</c> is no word of the person about the time. The default reminder
    /// counts minutes before a time, so it must not stop the usual time of a part of the day that the message names.
    /// </summary>
    private static bool IsOnlySuggestedReminder(string field, IReadOnlySet<string?> suggested) =>
        field is "reminder_enabled" or "reminder_times" && suggested.Contains(field);

    /// <summary>
    /// A create of one new habit whose message names weekdays one by one takes them as its days when the model sent a count
    /// for each week of the same size and no days. The person said Monday, Wednesday and Friday, not three times a week.
    /// Weekdays that the message names by number, such as 5a for Thursday, also replace as many other days that the model sent.
    /// </summary>
    private static bool FillNamedWeekdays(JsonObject root, string operation, string message)
    {
        var habit = operation != "bulk_create_habits" ? root
            : root["habits"] is JsonArray { Count: 1 } habits ? habits[0] as JsonObject : null;
        var named = StatedSchedule.NamedWeekdays(message);
        if (habit is null || named.Length == 0 || HasValue(habit["habit_id"])) return false;
        if (habit["days"] is JsonArray { Count: > 0 } sent)
        {
            if (sent.Count != named.Length || !StatedSchedule.NumbersEachWeekday(message, named)
                || named.All(day => sent.Any(value => value?.ToString() == day))) return false;
            habit["days"] = Days(named);
            return true;
        }
        if (named.Length == 1 && StatedSchedule.StatesCount(message)
            || habit["frequency_unit"]?.ToString() != "Week"
            || !int.TryParse(habit["frequency_quantity"]?.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var count)
            || count != named.Length) return false;
        habit["frequency_unit"] = "Day";
        habit["frequency_quantity"] = 1;
        habit.Remove("is_flexible");
        if (habit[Argument] is JsonArray offered)
            foreach (var name in offered.Where(name => name?.ToString() == "is_flexible").ToArray()) offered.Remove(name);
        habit["days"] = Days(named);
        return true;
    }

    private static string[] AskedReminder(string message)
    {
        var text = HabitNameMatcher.Normalize(message);
        if (!AskForReminder().IsMatch(text)) return [];
        return TimeBefore().IsMatch(text) ? ["reminder_enabled", "reminder_times"] : ["reminder_enabled"];
    }

    [GeneratedRegex(@"\b(?:remind\w*|notif\w*|alert\w*|alarm\w*|ping|lembr\w*|avis\w*)\b", RegexOptions.CultureInvariant)]
    private static partial Regex AskForReminder();

    [GeneratedRegex(@"\b(?:before|antes|early|earlier|ahead|prior)\b", RegexOptions.CultureInvariant)]
    private static partial Regex TimeBefore();

    private static JsonArray Days(IEnumerable<string> named) => new([.. named.Select(day => (JsonNode)JsonValue.Create(day)!)]);

    private static bool StatesOnlyATime(string message) => !ReminderWord().IsMatch(HabitNameMatcher.Normalize(message))
        && (StatedTimeOfDay.StatesTimeNumber(message) || StatedTimeOfDay.Named(message).Count > 0);

    /// <summary>
    /// An update that moves a habit to another time keeps the reminders of the habit. The default reminder is for a new item, so
    /// an update beside a new time holds it only as a suggestion, or when the message is about reminders.
    /// </summary>
    private static bool RemoveDefaultReminder(JsonNode? node)
    {
        if (node is JsonArray items) return items.Aggregate(false, (changed, item) => RemoveDefaultReminder(item) || changed);
        if (node is not JsonObject source) return false;
        var changed = source.ToArray().Aggregate(false, (any, property) => RemoveDefaultReminder(property.Value) || any);
        if (!HasValue(source["due_time"]) || source["reminder_enabled"]?.GetValueKind() != JsonValueKind.True
            || source["reminder_times"] is not JsonArray { Count: 1 } times || times[0]?.ToString() != $"{AppConstants.DefaultReminderMinutes}"
            || source[Argument] is JsonArray offered && offered.Any(name => name?.ToString() is "reminder_enabled" or "reminder_times"))
            return changed;
        source.Remove("reminder_enabled");
        source.Remove("reminder_times");
        return true;
    }

    [GeneratedRegex(@"\b(?:remind\w*|notif\w*|alert\w*|alarm\w*|lembr\w*|avis\w*|minut\w*|min|before|antes)\b", RegexOptions.CultureInvariant)]
    private static partial Regex ReminderWord();

    private static bool KeepScheduleNode(JsonNode? node, string message, bool creates, string[] requested,
        IReadOnlyList<StatedTimeOfDay.Part> parts)
    {
        var changed = false;
        if (node is JsonArray array)
            foreach (var item in array) changed |= KeepScheduleNode(item, message, creates, requested, parts);
        if (node is not JsonObject source) return changed;
        foreach (var property in source.ToArray())
            if (property.Key != Argument) changed |= KeepScheduleNode(property.Value, message, creates, requested, parts);
        var proposed = source[Argument];
        if (proposed is not (JsonArray or JsonObject)) return changed;
        var stated = StatedSchedule.Fields(message, creates, field => source[field] ?? (proposed as JsonObject)?[field]);
        stated.UnionWith(requested);
        var dueTime = source["due_time"] ?? (proposed as JsonObject)?["due_time"];
        if (TimeOnly.TryParseExact(dueTime?.ToString(), ["HH:mm", "HH:mm:ss"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            && (parts.Any(part => part.Holds(time)) || StatedTimeOfDay.StatesClockTime(message, time)))
            stated.Add("due_time");
        if (proposed is JsonArray names)
            foreach (var name in names.Where(name => stated.Contains(name?.ToString() ?? string.Empty)).ToArray())
                changed |= names.Remove(name);
        else if (proposed is JsonObject values)
            foreach (var field in stated.Where(values.ContainsKey).ToArray())
            {
                var value = values[field]?.DeepClone();
                changed |= values.Remove(field);
                if (source[field] is null) source[field] = value;
            }
        return changed;
    }
}
