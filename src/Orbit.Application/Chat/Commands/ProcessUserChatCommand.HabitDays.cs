using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Habits.Commands;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat.Commands;

public partial class ProcessUserChatCommandHandler
{
    /// <summary>
    /// Refuses a log, an undo or a skip that names a habit and a date which a preview of this turn already holds with another
    /// kind of entry (<see cref="HabitDaySlots"/>). The previews are those of the earlier rounds and those that the writes of this
    /// round before it prepared. The write holds no entry; its error names each habit and date, and its other records stay for a
    /// new call. Returns <c>null</c> when the write may run.
    /// </summary>
    private async Task<ToolCallOutcome?> RefuseHeldHabitDayAsync(AiToolCall call, AiToolCall resolved,
        IReadOnlyList<PendingAgentOperation> roundPrepared, ProcessUserChatCommand request, ToolExecutionAccumulator results,
        CancellationToken ct)
    {
        if (!HabitDaySlots.Tools.ContainsKey(resolved.Name))
            return null;
        var today = await execution.UserDateService.GetUserTodayAsync(request.UserId, ct);
        var incoming = HabitDaySlots.Read(resolved.Name, resolved.Args, SelectedHabits(resolved, results), today);
        var held = results.Previews.Prepared.Concat(roundPrepared).DistinctBy(pending => pending.Id)
            .Select(pending => (Stored: execution.PendingOperationStore.GetExecution(request.UserId, pending.Id), pending.Items))
            .Where(entry => entry.Stored is not null)
            .SelectMany(entry => HabitDaySlots.ReadHeld(entry.Stored!.OperationId, entry.Stored.Arguments, entry.Items, today)).ToList();
        if (incoming.Count == 0 || held.Count == 0)
            return null;
        var clashes = await HabitDaySlots.ClashesAsync(held, incoming,
            ids => LoadCountHabitsAsync(ids, request.UserId, results, ct),
            () => execution.UserDateService.GetUserWeekStartDayAsync(request.UserId, ct));
        if (clashes.Count == 0)
            return null;
        var titles = results.AllHabits.ToDictionary(habit => habit.Id, habit => habit.Title);
        var error = HabitDaySlots.Refusal(call.Id, clashes, id => titles.GetValueOrDefault(id, id.ToString()));
        var details = new Dictionary<string, object?>
        {
            ["message"] = error.Message,
            ["records"] = error.Records,
            ["clashes"] = clashes.Select(clash => new
            {
                habit_id = clash.HabitId,
                date = clash.Date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
            }).ToArray()
        };
        return new ToolCallOutcome(TypedToolError(call, error.Code, details), null, null, null, null, ChangeMeaning.IsError,
            FailureKey: error.Code, TypedError: error);
    }

    /// <summary>The habits that the filter of a write selects among the habits of the turn, for a write that holds no habit id.</summary>
    private static IEnumerable<Guid> SelectedHabits(AiToolCall resolved, ToolExecutionAccumulator results) =>
        resolved.Args.ValueKind == JsonValueKind.Object && resolved.Args.TryGetProperty("filter", out var filter)
            && filter.ValueKind == JsonValueKind.Object && BulkHabitToolArguments.ParseActionFilter(resolved.Args) is { Filter: { } selected }
            ? BulkHabitSelection.Select(results.AllHabits, selected).Select(habit => habit.Id) : [];

    /// <summary>The count habits among <paramref name="ids"/>, with their logs: the only habits whose remaining count the rule reads.</summary>
    private async Task<IReadOnlyList<Habit>> LoadCountHabitsAsync(IReadOnlyCollection<Guid> ids, Guid userId,
        ToolExecutionAccumulator results, CancellationToken ct)
    {
        var counted = results.AllHabits.Where(habit => ids.Contains(habit.Id) && habit.Schedule == HabitSchedule.Flexible)
            .Select(habit => habit.Id).ToList();
        return counted.Count == 0 ? []
            : [.. await data.HabitRepository.FindAsync(habit => habit.UserId == userId && counted.Contains(habit.Id),
                query => query.Include(habit => habit.Logs), ct)];
    }
}
