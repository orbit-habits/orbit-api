using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Orbit.Application.Chat.Tools;
using Orbit.Domain.Entities;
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
        if (OnlyHabitOfSummary(call, request, results) is not { } habit || !results.OneHabitSummariesRefused.Add(habit.Id))
            return null;
        return new(TypedToolError(call, SummaryHasNoHabitCount, new Dictionary<string, object?>
        {
            ["detail"] = "The message names one habit, and a summary of several days counts days of the whole account. Call get_habit_metrics now with the habit_id of records and the same period. Send this summary again only when the message asks about all the habits.",
            ["records"] = new[] { NamedHabit.Of(habit) }
        }), null, null, null, null, ChangeMeaning.IsError, FailureKey: SummaryHasNoHabitCount);
    }

    /// <summary>
    /// The calls of a round, with the metrics of the habit in place of a summary of several days when the message asks how many times
    /// the person did that one habit. No summary of the account answers that question, so the server reads the right record itself and
    /// spends no round on a refusal that the model can ignore.
    /// </summary>
    private static IReadOnlyList<AiToolCall> WithTheCountOfOneHabit(IReadOnlyList<AiToolCall> calls, ProcessUserChatCommand request, ToolExecutionAccumulator results) =>
        !AsksForACount().IsMatch(request.Message) ? calls
            : [.. calls.Select(call => OnlyHabitOfSummary(call, request, results) is { } habit ? MetricsOf(habit, call) : call)];

    private static AiToolCall MetricsOf(Habit habit, AiToolCall summary)
    {
        var args = JsonNode.Parse(summary.Args.GetRawText())!.AsObject();
        args.Remove("generate_narrative");
        args.Remove("language");
        args["habit_id"] = habit.Id.ToString();
        return summary with { Name = "get_habit_metrics", Args = JsonSerializer.SerializeToElement(args) };
    }

    /// <summary>The one habit that the message names, for a call that reads a summary of several days.</summary>
    private static Habit? OnlyHabitOfSummary(AiToolCall call, ProcessUserChatCommand request, ToolExecutionAccumulator results)
    {
        if (call.Name != "get_daily_summary" || !results.Policy.ChangePlan || !CoversSeveralDays(call.Args))
            return null;
        return results.AllHabits.Where(habit => habit.UserId == request.UserId && HabitNameMatcher.MentionsTitle(request.Message, habit.Title))
            .Take(2).ToArray() is [var habit] ? habit : null;
    }

    [GeneratedRegex(@"\b(?:how\s+(?:many\s+(?:times|days|completions)|often)|count|number\s+of\s+(?:times|days|completions)|quantas\s+vezes|quantos\s+dias|quantas\s+conclus[õo]es|n[úu]mero\s+de\s+(?:vezes|dias|conclus[õo]es))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AsksForACount();

    private static bool CoversSeveralDays(JsonElement args) =>
        JsonArgumentParser.GetOptionalString(args, "relative_period") is { Length: > 0 } period
            ? period.ToLowerInvariant() is not ("today" or "yesterday")
            : JsonArgumentParser.ParseDateOnly(args, "date_to") is { } to && to != JsonArgumentParser.ParseDateOnly(args, "date_from");
}
