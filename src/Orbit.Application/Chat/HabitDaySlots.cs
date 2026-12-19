using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Orbit.Application.Chat.Tools;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat;

public enum HabitDayWrite { Log, Unlog, Skip }

public sealed record HabitDaySlot(Guid HabitId, string Title, DateOnly Date, HabitDayWrite Write);

/// <summary>A refused write: the text for the model, each entry of its preview and the entries that collide.</summary>
public sealed record HabitDayRefusal(string Message, IReadOnlyList<HabitDaySlot> Entries, IReadOnlyList<HabitDaySlot> Colliding);

/// <summary>
/// One preview holds at most one log, unlog or skip entry for one habit and date. A count habit also holds a skip beside
/// a completion, or beside its undo, when the remaining count of the period covers every entry that adds an instance.
/// </summary>
public static class HabitDaySlots
{
    private static readonly Dictionary<string, HabitDayWrite> Writes = new(StringComparer.Ordinal)
    {
        ["log_habit"] = HabitDayWrite.Log,
        ["bulk_log_habits"] = HabitDayWrite.Log,
        ["unlog_habit"] = HabitDayWrite.Unlog,
        ["skip_habit"] = HabitDayWrite.Skip,
        ["bulk_skip_habits"] = HabitDayWrite.Skip
    };

    /// <summary>The write tools that act on one day of a habit.</summary>
    public static IEnumerable<string> Tools => Writes.Keys;

    /// <summary>The habits come from the preview items, so a name or filter counts. No date argument means today.</summary>
    public static IReadOnlyList<HabitDaySlot> Read(string operationId, JsonElement arguments,
        IReadOnlyList<PendingOperationItem>? items, DateOnly today)
    {
        if (operationId == AccountChangeSet.OperationName)
            return [.. (AccountChangeSet.Read(arguments) ?? []).SelectMany((member, index) => Read(member.OperationId,
                member.Arguments, items?.Where(item => item.ItemId.StartsWith($"{index}/", StringComparison.Ordinal)).ToArray(), today))];
        if (!Writes.TryGetValue(operationId, out var write))
            return [];
        return [.. (items ?? []).Where(item => item.EntityId is not null).DistinctBy(item => item.EntityId)
            .SelectMany(item => Dates(arguments, item.EntityId!.Value, today)
                .Select(date => new HabitDaySlot(item.EntityId!.Value, item.EntityName, date, write)))];
    }

    /// <summary>The habits that have a skip and another write on one date, so the count of the habit decides.</summary>
    public static IReadOnlyList<Guid> Meetings(IEnumerable<HabitDaySlot> entries) =>
        [.. entries.GroupBy(entry => (entry.HabitId, entry.Date))
            .Where(day => day.Any(entry => entry.Write == HabitDayWrite.Skip) && day.Any(entry => entry.Write != HabitDayWrite.Skip))
            .Select(day => day.Key.HabitId).Distinct()];

    /// <summary>The entries of <paramref name="added"/> that the preview cannot hold beside <paramref name="held"/>.</summary>
    public static IReadOnlyList<HabitDaySlot> Refused(IReadOnlyList<HabitDaySlot> held, IReadOnlyList<HabitDaySlot> added,
        IReadOnlyDictionary<Guid, Habit> habits, int weekStartDay)
    {
        var accepted = held.ToList();
        var refused = new List<HabitDaySlot>();
        foreach (var entry in added)
            (CanHold(accepted, entry, habits, weekStartDay) ? accepted : refused).Add(entry);
        return refused;
    }

    private static bool CanHold(List<HabitDaySlot> accepted, HabitDaySlot entry,
        IReadOnlyDictionary<Guid, Habit> habits, int weekStartDay)
    {
        var joined = accepted.Where(other => other.HabitId == entry.HabitId).Append(entry).ToArray();
        var shared = joined.GroupBy(other => other.Date).Where(day => day.Count() > 1).ToArray();
        var sameDay = joined.Where(other => other.Date == entry.Date).ToArray();
        if (sameDay.Length == 1 && (entry.Write == HabitDayWrite.Unlog || shared.Length == 0))
            return true;
        if (sameDay.Length > 2 || sameDay.Length == 2 && sameDay.Count(other => other.Write == HabitDayWrite.Skip) != 1)
            return false;
        return habits.TryGetValue(entry.HabitId, out var habit) && habit.Schedule == HabitSchedule.Flexible
            && shared.All(day => joined.Count(other => other.Write != HabitDayWrite.Unlog
                && habit.CompletionPeriod(other.Date, weekStartDay) == habit.CompletionPeriod(day.Key, weekStartDay))
                <= habit.GetRemainingCompletions(day.Key, habit.Logs, weekStartDay));
    }

    private static IEnumerable<DateOnly> Dates(JsonElement arguments, Guid habitId, DateOnly today)
    {
        foreach (var field in new[] { BulkItemsArgument.StoredName, BulkItemsArgument.Name })
            if (arguments.TryGetProperty(field, out var entries) && entries.ValueKind == JsonValueKind.Array)
                return entries.EnumerateArray()
                    .Where(entry => Guid.TryParse(JsonArgumentParser.GetOptionalString(entry, "habit_id"), out var id) && id == habitId)
                    .Select(entry => JsonArgumentParser.ParseDateOnly(entry, "date") ?? today);
        if (arguments.TryGetProperty("dates", out var dates) && dates.ValueKind == JsonValueKind.Array)
            return dates.EnumerateArray().Select(date => date.Deserialize<DateOnly>());
        return [JsonArgumentParser.ParseDateOnly(arguments, "date") ?? today];
    }
}

/// <summary>Reads what <see cref="HabitDaySlots.Refused"/> needs, only when a skip and another write of a count habit meet.</summary>
internal static class HabitDaySlotCheck
{
    public static async Task<IReadOnlyList<HabitDaySlot>> RefusedAsync(IGenericRepository<Habit> habitRepository,
        IUserDateService userDateService, Guid userId, IReadOnlyList<HabitDaySlot> held, IReadOnlyList<HabitDaySlot> added,
        CancellationToken ct)
    {
        var meetings = HabitDaySlots.Meetings(held.Concat(added));
        var counted = meetings.Count == 0 ? [] : await habitRepository.FindAsync(
            habit => habit.UserId == userId && habit.Schedule == HabitSchedule.Flexible && meetings.Contains(habit.Id),
            query => query.Include(habit => habit.Logs), ct);
        var weekStartDay = counted.Count == 0 ? 0 : await userDateService.GetUserWeekStartDayAsync(userId, ct);
        return HabitDaySlots.Refused(held, added, counted.ToDictionary(habit => habit.Id), weekStartDay);
    }
}
