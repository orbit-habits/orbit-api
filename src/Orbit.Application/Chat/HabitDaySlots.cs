using System.Globalization;
using System.Text.Json;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat;

/// <summary>What a write does to one habit on one day.</summary>
public enum HabitDayKind
{
    Log,
    Unlog,
    Skip
}

/// <summary>One entry of a preview: the habit, the day and what the write does to it.</summary>
public readonly record struct HabitDaySlot(Guid HabitId, DateOnly Date, HabitDayKind Kind);

/// <summary>A habit and a date that two writes of one turn both name.</summary>
public readonly record struct HabitDayClash(Guid HabitId, DateOnly Date);

/// <summary>
/// The one rule of the habit days of a turn: a preview of one turn holds at most one log, unlog or skip entry for one habit and
/// date. A person who reads "skip" and "done" for one habit on one day cannot tell what approval does, and the checks of approval
/// run against the state before the earlier entry, so the pair fails or writes nothing. A habit with a count per week, month or
/// year holds a skip beside a completion, or beside the undo of a completion, when the remaining count of the period covers each
/// write that adds an instance: the checks of approval pass for those. Two writes of one kind on one day stay one entry, as
/// <see cref="WriteArrayForms.WithoutHeld"/> keeps them.
/// </summary>
public static class HabitDaySlots
{
    private const string DateFormat = "yyyy-MM-dd";

    /// <summary>The write tools that act on a habit on a day, with what each does.</summary>
    public static IReadOnlyDictionary<string, HabitDayKind> Tools { get; } = new Dictionary<string, HabitDayKind>(StringComparer.Ordinal)
    {
        ["log_habit"] = HabitDayKind.Log,
        ["bulk_log_habits"] = HabitDayKind.Log,
        ["unlog_habit"] = HabitDayKind.Unlog,
        ["skip_habit"] = HabitDayKind.Skip,
        ["bulk_skip_habits"] = HabitDayKind.Skip
    };

    /// <summary>
    /// The write tools that take a habit and act on no day of it: they create, edit, move, tag, link, delete or restore the habit, or undo a skip by its id.
    /// A tool that takes a habit and is in neither this list nor <see cref="Tools"/> fails <c>HabitDaySlotsCoverageTests</c>.
    /// </summary>
    public static IReadOnlySet<string> ActOnNoDay { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "update_habit", "bulk_update_habits", "bulk_reschedule_habits", "bulk_update_habit_emojis", "move_habit", "move_habit_parent",
        "delete_habit", "bulk_delete_habits", "restore_habits", "duplicate_habit", "assign_tags", "update_checklist",
        "link_goals_to_habit", "link_habits_to_goal", "create_goal", "update_goal", "reorder_habits", "undo_skip_habit", "create_habit", "create_sub_habit"
    };

    /// <summary>
    /// The entries of one write. The habits come from the items of its preview, so a write that selects by name or filter is held
    /// too; <paramref name="previewHabits"/> is empty when the write has no preview yet, and the arguments then name the habits.
    /// An entry that holds its own date keeps it. The others take <c>date</c>, each of <c>dates</c>, or <paramref name="today"/>.
    /// </summary>
    public static IReadOnlyList<HabitDaySlot> Read(string operationId, JsonElement arguments, IEnumerable<Guid> previewHabits, DateOnly today)
    {
        if (!Tools.TryGetValue(operationId, out var kind) || arguments.ValueKind != JsonValueKind.Object)
            return [];
        var date = DateOf(arguments, "date") ?? today;
        foreach (var field in new[] { BulkItemsArgument.StoredName, "items" })
            if (arguments.TryGetProperty(field, out var entries) && entries.ValueKind == JsonValueKind.Array)
                return [.. entries.EnumerateArray().Where(entry => entry.ValueKind == JsonValueKind.Object)
                    .Select(entry => (Habit: IdOf(entry, "habit_id"), Date: DateOf(entry, "date") ?? date))
                    .Where(entry => entry.Habit is not null).Select(entry => new HabitDaySlot(entry.Habit!.Value, entry.Date, kind))];
        var habits = previewHabits.Distinct().ToList();
        if (habits.Count == 0)
        {
            if (IdOf(arguments, "habit_id") is { } single)
                habits.Add(single);
            if (arguments.TryGetProperty("habit_ids", out var ids) && ids.ValueKind == JsonValueKind.Array)
                habits.AddRange(ids.EnumerateArray().Select(IdOf).OfType<Guid>());
        }
        var dates = arguments.TryGetProperty("dates", out var listed) && listed.ValueKind == JsonValueKind.Array
            ? listed.EnumerateArray().Select(DateOf).OfType<DateOnly>().Distinct().ToList() : [date];
        return [.. habits.Distinct().SelectMany(habit => dates.Select(day => new HabitDaySlot(habit, day, kind)))];
    }

    /// <summary>
    /// The entries of a stored preview: those of <see cref="Read"/>, or, for a change set, those of each member, with the items
    /// of the member found by the <c>index/</c> prefix of their ids.
    /// </summary>
    public static IReadOnlyList<HabitDaySlot> ReadHeld(string operationId, JsonElement arguments,
        IReadOnlyList<PendingOperationItem>? items, DateOnly today)
    {
        if (operationId != AccountChangeSet.OperationName)
            return Read(operationId, arguments, Habits(items), today);
        var members = AccountChangeSet.Read(arguments) ?? [];
        return [.. members.SelectMany((member, index) => Read(member.OperationId, member.Arguments,
            Habits(items?.Where(item => item.ItemId.StartsWith($"{index}/", StringComparison.Ordinal)).ToList()), today))];
    }

    private static IEnumerable<Guid> Habits(IReadOnlyList<PendingOperationItem>? items) =>
        (items ?? []).Select(item => item.EntityId).OfType<Guid>();

    /// <summary>
    /// The habits and dates that <paramref name="incoming"/> names beside a different kind of entry that <paramref name="held"/>
    /// already holds, less the pairs that a count habit holds together. <paramref name="countHabits"/> loads, with their logs, the
    /// count habits among the given ids, and is called only when a skip meets another write of a habit.
    /// </summary>
    public static async Task<IReadOnlyList<HabitDayClash>> ClashesAsync(IReadOnlyList<HabitDaySlot> held, IReadOnlyList<HabitDaySlot> incoming,
        Func<IReadOnlyCollection<Guid>, Task<IReadOnlyList<Habit>>> countHabits, Func<Task<int>> weekStartDay)
    {
        var all = held.Concat(incoming).Distinct().ToList();
        var meetings = incoming.Where(slot => held.Any(other => other.HabitId == slot.HabitId && other.Date == slot.Date && other.Kind != slot.Kind))
            .Select(slot => new HabitDayClash(slot.HabitId, slot.Date)).Distinct().ToList();
        var pairs = meetings.Where(meeting => IsSkipPair(all, meeting)).ToList();
        if (pairs.Count == 0)
            return meetings;
        var habits = (await countHabits([.. pairs.Select(meeting => meeting.HabitId).Distinct()])).ToDictionary(habit => habit.Id);
        var weekStart = habits.Count > 0 ? await weekStartDay() : 1;
        return [.. meetings.Where(meeting => !pairs.Contains(meeting) || !habits.TryGetValue(meeting.HabitId, out var habit)
            || !CoversWrites(habit, all, meeting.Date, weekStart))];
    }

    /// <summary>The day holds exactly a skip and one other kind of entry, the only pairs that a count habit can hold.</summary>
    private static bool IsSkipPair(IReadOnlyList<HabitDaySlot> all, HabitDayClash day)
    {
        var kinds = all.Where(slot => slot.HabitId == day.HabitId && slot.Date == day.Date).Select(slot => slot.Kind).Distinct().ToList();
        return kinds.Count == 2 && kinds.Contains(HabitDayKind.Skip);
    }

    /// <summary>
    /// The remaining count of the period of <paramref name="date"/> covers each entry of the habit in that period that adds an
    /// instance, a log or a skip. An undo adds none.
    /// </summary>
    private static bool CoversWrites(Habit habit, IReadOnlyList<HabitDaySlot> all, DateOnly date, int weekStartDay)
    {
        if (habit.Schedule != HabitSchedule.Flexible)
            return false;
        var (start, end) = habit.CompletionPeriod(date, weekStartDay);
        var adding = all.Count(slot => slot.HabitId == habit.Id && slot.Kind != HabitDayKind.Unlog && slot.Date >= start && slot.Date <= end);
        return adding <= habit.GetRemainingCompletions(date, habit.Logs, weekStartDay);
    }

    /// <summary>
    /// The error for a write that names a habit and a date that an earlier write holds. It names each habit and date, so the model can
    /// keep one of the two writes or ask the person: https://platform.claude.com/docs/en/agents-and-tools/tool-use/handle-tool-calls
    /// </summary>
    public static ChangeError Refusal(string change, IReadOnlyList<HabitDayClash> clashes, Func<Guid, string> titleOf)
    {
        var days = string.Join("; ", clashes.Select(clash => $"{titleOf(clash.HabitId)} on {clash.Date.ToString(DateFormat, CultureInfo.InvariantCulture)}"));
        return new ChangeError(change, "arguments", ChangeListCompiler.RecordInTwoChanges,
            $"A preview of this request already holds a change for the same habit and date: {days}. A habit holds one log, undo or skip for one date, so keep one of the two changes, or ask the person which one to keep. Send this change again without these records, and its other records stay.",
            Candidates: [.. clashes.Select(clash => clash.HabitId.ToString()).Distinct()],
            Records: [.. clashes.Select(clash => clash.HabitId).Distinct().Select(id => new NamedHabit(id.ToString(), titleOf(id)))]);
    }

    private static Guid? IdOf(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) ? IdOf(value) : null;

    private static Guid? IdOf(JsonElement value) =>
        value.ValueKind == JsonValueKind.String && Guid.TryParse(value.GetString(), out var id) ? id : null;

    private static DateOnly? DateOf(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) ? DateOf(value) : null;

    private static DateOnly? DateOf(JsonElement value) =>
        value.ValueKind == JsonValueKind.String && DateOnly.TryParseExact(value.GetString(), DateFormat, CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var date) ? date : null;
}
