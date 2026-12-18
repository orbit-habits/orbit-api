using System.Globalization;
using System.Text.Json;
using Orbit.Application.Chat.Models;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat.Commands;

public partial class ProcessUserChatCommandHandler
{
    private const int MaxAskedTitle = 60;

    /// <summary>The change kinds that pick stored habits, so a question about the habits can repair them.</summary>
    private static readonly HashSet<string> HabitPickingKinds = new(StringComparer.Ordinal)
    {
        "bulk_delete_habits", "bulk_update_habits", "bulk_update_habit_emojis", "bulk_reschedule_habits",
        "update_habit", "move_habit_parent", "bulk_log_habits", "bulk_skip_habits"
    };

    /// <summary>
    /// A turn whose lists were all refused, or that holds nothing but an <c>ask</c> with invalid arguments, asks which
    /// habits of the same-title set the person means, in place of the not-prepared or empty answer. The server writes the
    /// card with no model call. It asks once: a card answer, or an earlier question about the set, keeps the answer of the
    /// turn, and so does a client that cannot show the card. Rasa asks the person before it gives up:
    /// https://legacy-docs-oss.rasa.com/docs/rasa/fallback-handoff/
    /// </summary>
    private async Task<bool> TryAskSameTitleAsync(ProcessUserChatCommand request, ChatContext context,
        ToolExecutionAccumulator results, CancellationToken ct)
    {
        if (!results.Policy.ChangePlan || !(results.ChangesNotPrepared || HoldsOnlyARefusedAsk(results)) || results.AskBlock is not null
            || request.BlockAnswer is not null || !AskEnabled(request, context)
            || SameTitleQuestion(request, results, context.Language) is not { } ask)
            return false;
        var decision = await DecideChangePlanAskAsync(ask, request, results, ct);
        if (!decision.WillIssue)
            return false;
        results.Previews.Withdraw(request.UserId, execution.PendingOperationStore);
        results.ActionResults.RemoveAll(action => action.Status == ActionStatus.Failed);
        var outcome = await IssueChangePlanAskAsync(decision, request, results, ct);
        results.EvalTrace?.Record(ask, outcome.ToolResult, AgentOperationStatus.Succeeded, omitData: false);
        if (results.Recording is { Enabled: true } recording)
        {
            recording.ToolResults.Add(outcome.ToolResult);
            recording.ToolCalls.Add(new ConversationToolCall(ask.Id, ask.Name, ask.Args.Clone(), true, null));
        }
        return true;
    }

    private static bool HoldsOnlyARefusedAsk(ToolExecutionAccumulator results) =>
        results.RefusedAsk is not null && !results.AskRefusedAsAnswered && !results.Previews.HoldsChange
        && results.PendingOperations.Count == 0 && results.ActionResults.Count == 0 && results.PendingSelection is null;

    /// <summary>
    /// The <c>ask</c> about the one same-title set that a message of the person names and that the refused lists change,
    /// or <c>null</c> when no set or more than one set fits. When the refused lists name no record, only the message of
    /// this turn can name the set. With no refused list, the refused <c>ask</c> stands for it, except one that sets up a
    /// new habit, and its own question stays when it asks which records and fits the card.
    /// </summary>
    private static AiToolCall? SameTitleQuestion(ProcessUserChatCommand request, ToolExecutionAccumulator results,
        string? language)
    {
        var refused = results.RefusedChanges.Where(change => HabitPickingKinds.Contains(ChangeKinds.KindOf(change.Kind))).ToArray();
        var asked = results.RefusedChanges.Count == 0 && results.RefusedAsk is { Args.ValueKind: JsonValueKind.Object } call
            && JsonArgumentParser.GetOptionalString(call.Args, "missing_input") != "habit_setup" ? call : null;
        if (refused.Length == 0 && asked is null)
            return null;
        var named = refused.SelectMany(change => ChangeListCompiler.RecordIds(change.Arguments)).ToHashSet();
        var messages = named.Count == 0 ? [request.Message] : PersonMessages(request);
        var sets = results.AllHabits.Where(habit => habit.UserId == request.UserId)
            .GroupBy(habit => HabitNameMatcher.TitleKey(habit.Title))
            .Where(set => set.Count() > 1
                && messages.Any(message => HabitNameMatcher.MentionsTitle(message, set.First().Title))
                && (named.Count == 0 || set.Any(habit => named.Contains(habit.Id))))
            .ToArray();
        if (sets is not [var only] || AlreadyAsked(request.History, only.ToArray()))
            return null;
        var title = only.First().Title;
        var key = refused.Length == 0 ? "chat.answer.askSameTitleMean"
            : refused.Any(change => ChangeKinds.KindOf(change.Kind) == "bulk_delete_habits") ? "chat.answer.askSameTitleDelete"
            : refused.All(change => ChangeKinds.KindOf(change.Kind) is "bulk_log_habits" or "bulk_skip_habits") ? "chat.answer.askSameTitleMean"
            : "chat.answer.askSameTitleChange";
        var question = (asked is null ? null : RecordsQuestionOf(asked.Args))
            ?? string.Format(CultureInfo.InvariantCulture, ErrorCopy.Resolve(key, LocaleHelper.IsPortuguese(language)),
                CardLabel.Shorten(title, MaxAskedTitle));
        return new AiToolCall("ask", "server-same-title-" + (asked?.Id ?? refused[0].Id), JsonSerializer.SerializeToElement(new Dictionary<string, object>
        {
            ["form"] = AiBlockKinds.Choice,
            ["missing_input"] = "record_selection",
            ["question"] = question,
            [AskTool.AboutArgument] = only.Select(habit => habit.Id.ToString()),
            [AskTool.SeveralArgument] = true,
            ["allowFreeText"] = false
        }));
    }

    private static string? RecordsQuestionOf(JsonElement args) =>
        JsonArgumentParser.GetOptionalString(args, "missing_input") is "record_selection" or "bulk_selection"
        && JsonArgumentParser.GetOptionalString(args, "question") is { Length: > 0 and <= 120 } question
        && !string.IsNullOrWhiteSpace(question) ? question : null;

    private static bool AlreadyAsked(IReadOnlyList<ChatHistoryMessage>? history, IReadOnlyList<Habit> set)
    {
        var cardIds = LastAssistantOptionIds(history);
        return set.Any(habit => cardIds.Contains(habit.Id.ToString()))
            || LastAssistantQuestion(history) is { } question && CardLabel.Mentions(question, set[0].Title);
    }
}
