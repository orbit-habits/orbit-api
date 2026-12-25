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
    /// A turn whose lists were all refused, or that holds nothing but refused <c>ask</c> calls, asks in place of the
    /// not-prepared or empty answer. The server writes a card about the same-title habits with no model call, or shows the
    /// valid card that it refused so the model would prepare the change. A card answer and an answered decision are not
    /// asked again, unless <paramref name="mustAsk"/> says that a change list is still refused and the turn spent its
    /// rounds or refused to delete more than the person named. So a turn that only had a refused <c>ask</c> can still fail,
    /// which refunds the message of a card answer. A client that cannot show the card keeps the answer of the turn. Rasa
    /// asks the person before it gives up: https://legacy-docs-oss.rasa.com/docs/rasa/fallback-handoff/
    /// </summary>
    private async Task<bool> TryAskSameTitleAsync(ProcessUserChatCommand request, ChatContext context,
        ToolExecutionAccumulator results, string? reply, bool mustAsk, CancellationToken ct)
    {
        if (!results.Policy.ChangePlan || !(results.ChangesNotPrepared || HoldsOnlyARefusedAsk(results)) || results.AskBlock is not null
            || request.BlockAnswer is not null && !mustAsk || !AskEnabled(request, context))
            return false;
        var held = results.HeldAsk is var (call, definition, user, onlyForNoReply)
            && (!onlyForNoReply || string.IsNullOrWhiteSpace(reply))
            ? new ChangePlanAskDecision(call, definition, user, null)
            : null;
        var decision = SameTitleQuestion(request, results, context.Language, mustAsk) is { } ask
            ? await DecideChangePlanAskAsync(ask, request, results, ct, mustAsk)
            : null;
        if (decision is not { WillIssue: true })
            decision = results.AskRefusals.HasAnsweredRefusal ? null : held;
        if (decision is null)
            return false;
        await results.Previews.WithdrawAsync(request.UserId, execution.PendingOperationStore);
        results.ActionResults.RemoveAll(action => action.Status == ActionStatus.Failed);
        var outcome = await IssueChangePlanAskAsync(decision, request, results, ct);
        results.EvalTrace?.Record(decision.Call, outcome.ToolResult, AgentOperationStatus.Succeeded, omitData: false);
        if (results.Recording is { Enabled: true } recording)
        {
            recording.ToolResults.Add(outcome.ToolResult);
            recording.ToolCalls.Add(new ConversationToolCall(decision.Call.Id, decision.Call.Name, decision.Call.Args.Clone(), true, null));
        }
        return true;
    }

    private static bool HoldsOnlyARefusedAsk(ToolExecutionAccumulator results) =>
        (results.RefusedAsk is not null || results.HeldAsk is not null) && !results.AskRefusals.HasAnsweredRefusal
        && !results.Previews.HoldsChange && results.PendingOperations.Count == 0 && results.ActionResults.Count == 0
        && results.PendingSelection is null && results.RefusedChanges.Count == 0;

    /// <summary>
    /// The <c>ask</c> about the same-title sets that a message of the person names and that the refused lists change, or,
    /// when the messages name no such set, the sets of the records that the refused calls name. It is <c>null</c> when no
    /// set fits or the sets hold more records than a card does. When the refused lists name no record, only the message of
    /// this turn can name a set, or with <paramref name="askAgain"/> the newest message that names one, and a set that
    /// was asked before can be asked again. With no refused list, the refused <c>ask</c> stands for it, except one that
    /// sets up a new habit, and its own question stays when it asks which records and fits the card.
    /// </summary>
    private static AiToolCall? SameTitleQuestion(ProcessUserChatCommand request, ToolExecutionAccumulator results,
        string? language, bool askAgain)
    {
        var refused = results.RefusedChanges.Where(change => HabitPickingKinds.Contains(ChangeKinds.KindOf(change.Kind))).ToArray();
        var asked = results.RefusedChanges.Count == 0 && results.RefusedAsk is { Args.ValueKind: JsonValueKind.Object } call
            && JsonArgumentParser.GetOptionalString(call.Args, "missing_input") != "habit_setup" ? call : null;
        if (refused.Length == 0 && asked is null)
            return null;
        var named = refused.SelectMany(change => ChangeListCompiler.RecordIds(change.Arguments)).ToHashSet();
        var sets = results.AllHabits.Where(habit => habit.UserId == request.UserId)
            .GroupBy(habit => HabitNameMatcher.TitleKey(habit.Title))
            .Where(set => set.Count() > 1)
            .OrderBy(set => set.Key, StringComparer.Ordinal)
            .ToArray();
        var messages = named.Count > 0 ? PersonMessages(request)
            : [(askAgain ? PersonMessages(request).LastOrDefault(message =>
                sets.Any(set => HabitNameMatcher.MentionsTitle(message, set.First().Title))) : null) ?? request.Message];
        var chosen = sets.Where(set => messages.Any(message => HabitNameMatcher.MentionsTitle(message, set.First().Title))
            && (named.Count == 0 || set.Any(habit => named.Contains(habit.Id)))).ToArray();
        if (chosen.Length == 0)
        {
            if (asked is not null && AboutRecords(asked.Args) is { } about)
                named.UnionWith(about.Select(id => Guid.TryParse(id, out var parsed) ? parsed : Guid.Empty));
            chosen = sets.Where(set => set.Any(habit => named.Contains(habit.Id))).ToArray();
        }
        var records = chosen.SelectMany(set => set).ToArray();
        if (records.Length is 0 or > MaxQuestionRecords || !askAgain && chosen.Any(set => AlreadyAsked(request.History, set.ToArray())))
            return null;
        var titles = string.Join("”, “", chosen.Select(set => CardLabel.Shorten(set.First().Title, MaxAskedTitle / chosen.Length)));
        var key = refused.Length == 0 ? "chat.answer.askSameTitleMean"
            : refused.Any(change => ChangeKinds.KindOf(change.Kind) == "bulk_delete_habits") ? "chat.answer.askSameTitleDelete"
            : refused.All(change => ChangeKinds.KindOf(change.Kind) is "bulk_log_habits" or "bulk_skip_habits") ? "chat.answer.askSameTitleMean"
            : "chat.answer.askSameTitleChange";
        var question = (asked is null ? null : RecordsQuestionOf(asked.Args))
            ?? string.Format(CultureInfo.InvariantCulture, ErrorCopy.Resolve(key, LocaleHelper.IsPortuguese(language)), titles);
        return new AiToolCall("ask", "server-same-title-" + (asked?.Id ?? refused[0].Id), JsonSerializer.SerializeToElement(new Dictionary<string, object>
        {
            ["form"] = AiBlockKinds.Choice,
            ["missing_input"] = "record_selection",
            ["question"] = question,
            [AskTool.AboutArgument] = records.Select(habit => habit.Id.ToString()),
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
