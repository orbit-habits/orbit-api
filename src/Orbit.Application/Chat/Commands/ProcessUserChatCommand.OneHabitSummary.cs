using System.Text.Json;
using Orbit.Application.Chat.Tools;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat.Commands;

public partial class ProcessUserChatCommandHandler
{
    private const string SummaryHasNoHabitCount = "summary_has_no_habit_count";

    /// <summary>The refusal of a call that the server gives before the call runs: a reference that names nothing, or the wrong summary.</summary>
    private ToolCallOutcome? RefusalBeforeRun(AiToolCall call, ProcessUserChatCommand request, ToolExecutionAccumulator results) =>
        ReferenceFailureOutcome(call) ?? OneHabitSummaryRefusal(call, request, results);

    /// <summary>
    /// The refusal, once for each turn, of a summary of several days for a message that names exactly one habit. That summary counts
    /// the days of the account, so its card gives no count of the habit that the person asked about.
    /// </summary>
    private static ToolCallOutcome? OneHabitSummaryRefusal(AiToolCall call, ProcessUserChatCommand request, ToolExecutionAccumulator results)
    {
        if (call.Name != "get_daily_summary" || !results.Policy.ChangePlan || !CoversSeveralDays(call.Args))
            return null;
        var named = results.AllHabits.Where(habit => habit.UserId == request.UserId && HabitNameMatcher.MentionsTitle(request.Message, habit.Title)).ToArray();
        if (named is not [var habit] || !results.OneHabitSummariesRefused.Add(habit.Id))
            return null;
        return new(TypedToolError(call, SummaryHasNoHabitCount, new Dictionary<string, object?>
        {
            ["detail"] = "The message names one habit, and a summary of several days counts days of the whole account. Call get_habit_metrics now with the habit_id of records and the same period. Send this summary again only when the message asks about all the habits.",
            ["records"] = new[] { NamedHabit.Of(habit) }
        }), null, null, null, null, ChangeMeaning.IsError, FailureKey: SummaryHasNoHabitCount);
    }

    private static bool CoversSeveralDays(JsonElement args) =>
        JsonArgumentParser.GetOptionalString(args, "relative_period") is { Length: > 0 } period
            ? period.ToLowerInvariant() is not ("today" or "yesterday")
            : JsonArgumentParser.ParseDateOnly(args, "date_to") is { } to && to != JsonArgumentParser.ParseDateOnly(args, "date_from");
}
