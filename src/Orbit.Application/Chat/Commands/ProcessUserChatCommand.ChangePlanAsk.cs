using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Orbit.Application.Chat.References;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat.Commands;

public partial class ProcessUserChatCommandHandler
{
    private const int MaxChoiceRecords = 4;
    private const int MaxQuestionRecords = 10;

    /// <summary>The questions of one turn that <c>items_already_named</c> refuses, so a model that asks again still gets the refusal.</summary>
    private const int MaxNamedItemsRefusals = 3;

    private sealed record ChangePlanAskDecision(AiToolCall Call, AiBlockDefinition? Definition, User? User, ToolCallOutcome? Refusal)
    {
        public bool WillIssue => Definition is not null;
    }

    /// <summary>The <c>ask</c> of the <c>ai_change_plan</c> path: no read-before-ask gate, <c>about</c> record hydration, and typed errors.</summary>
    private async Task<ToolCallOutcome> ExecuteChangePlanAskAsync(AiToolCall call, ProcessUserChatCommand request,
        ToolExecutionAccumulator results, CancellationToken ct)
    {
        var decision = await DecideChangePlanAskAsync(call, request, results, ct);
        return decision.Refusal ?? await IssueChangePlanAskAsync(decision, request, results, ct);
    }

    private async Task<ChangePlanAskDecision?> DecideRoundAskAsync(AiToolCall? ask, ProcessUserChatCommand request,
        ToolExecutionAccumulator results, CancellationToken ct)
    {
        if (ask is null)
            return null;
        using var phase = ChatTurnTimer.Measure(ChatPhase.ToolCall);
        var asked = NormalizeExecutionArguments(ask with { Args = AskTool.ExecutionArguments(ask.Args) });
        if (_referenceTurn?.FailureOf(asked.Id) is { } referenceFailure)
        {
            results.RefusedAsk = asked;
            return new(asked, null, null, new ToolCallOutcome(new AiToolCallResult(asked.Name, asked.Id, false, null, null,
                referenceFailure.Error() + AskRecoveryInstruction(request, results)), null, null, null, null, ChangeMeaning.IsError,
                FailureKey: NormalizedToolCall.ErrorCode));
        }
        return await DecideChangePlanAskAsync(asked, request, results, ct);
    }

    /// <summary>
    /// Decides the <c>ask</c> of a change-list response before the list compiles: parses the card and runs each refusal
    /// once, without issuing a block. Only a card that will be issued or a <c>repeated_decision</c> refusal counts as the
    /// question of the turn.
    /// With <paramref name="owed"/>, the card is the one that the server owes the person at the end of a turn, so no
    /// refusal that sends the model back to prepare the change applies.
    /// </summary>
    private async Task<ChangePlanAskDecision> DecideChangePlanAskAsync(AiToolCall call, ProcessUserChatCommand request,
        ToolExecutionAccumulator results, CancellationToken ct, bool owed = false)
    {
        var flags = await data.FeatureFlagService.GetEnabledKeysForUserAsync(request.UserId, ct);
        if (request.AuthMethod != AgentAuthMethod.Jwt || flags.Contains(FeatureFlagKeys.AiAskBlocksDisabled)
            || flags.Contains(FeatureFlagKeys.AiPartsDisabled) || request.ClientContext?.SupportsParts != true || results.AskBlock is not null)
            return new(call, null, null, TypedAskError(call, "ask_unavailable"));
        var client = request.ClientContext;
        var kinds = client.PartKinds ?? [];
        var user = await data.UserRepository.GetByIdAsync(request.UserId, ct);
        var card = AboutRecords(call.Args) is { } about
            ? RecordsCard(call, WholeSameTitleSets(about, request, results, kinds), request.UserId, AccountHabits.Of(results.AllHabits), kinds,
                LocaleHelper.IsPortuguese(ChatLocale.Resolve(client, user?.Language)), request.Message)
            : await ParseChangePlanAskAsync(call, request.UserId, client, ct);
        if (card.Error is { } error)
        {
            results.RefusedAsk = call;
            return new(call, null, user, error);
        }
        var targetIds = AskTargetIds(card.Definition!);
        if (!owed && ChangePlanRepeatedDecisionError(targetIds, results) is { } repeated)
        {
            results.AskRefusals.RecordAnsweredDecision(targetIds);
            results.AskedRecords.UnionWith(WithHierarchy(targetIds.ToHashSet(), results.AllHabits));
            return new(call, null, user, TypedAskError(call, AskRefusalLedger.RepeatedDecision, new Dictionary<string, object?> { ["detail"] = repeated }));
        }
        if (!owed && SettledAskRefusal(card.Definition!, call.Args, targetIds, request, results) is { } settled)
        {
            var answered = settled.Code == AskRefusalLedger.RepeatedDecision;
            if (answered)
                results.AskedRecords.UnionWith(WithHierarchy(targetIds.ToHashSet(), results.AllHabits));
            var namesEveryItem = settled.Code == "items_already_named";
            if (!namesEveryItem)
                results.RefusedAsk = call;
            if (kinds.Contains(card.Definition!.Form, StringComparer.Ordinal))
                results.HeldAsk = (call with { Id = "server-held-" + call.Id }, card.Definition, user, namesEveryItem);
            var details = new Dictionary<string, object?> { ["detail"] = settled.Detail };
            if (settled.Records.Count > 0)
                details["records"] = settled.Records;
            return new(call, null, user, TypedAskError(call, settled.Code, details));
        }
        if (kinds.Contains(card.Definition!.Form, StringComparer.Ordinal))
            return new(call, card.Definition, user, null);
        results.RefusedAsk = call;
        return new(call, null, user, TypedAskError(call, "ask_form_unsupported"));
    }

    private async Task<ToolCallOutcome> IssueChangePlanAskAsync(ChangePlanAskDecision decision,
        ProcessUserChatCommand request, ToolExecutionAccumulator results, CancellationToken ct)
    {
        results.AskRefusals.ClearAnsweredRefusals();
        return await IssueAskBlockAsync(decision.Call, decision.Definition!, request, results, decision.User, ct);
    }

    private async Task<RecordsCardVerdict> ParseChangePlanAskAsync(AiToolCall call, Guid userId,
        AgentClientContext client, CancellationToken ct)
    {
        if (!CanAttemptAsk(call.Args, client))
            return new(null, TypedAskError(call, "ask_form_unsupported"));
        if (ai.ToolRegistry.GetTool("ask") is not { } tool)
            return new(null, TypedAskError(call, "ask_unavailable"));
        var result = await tool.ExecuteAsync(call.Args, userId, ct);
        return result is { Success: true, Payload: AiBlockDefinition parsed }
            ? new(AskBlockNegotiation.Definition(parsed, client, call.Args), null)
            : new(null, TypedAskError(call, "ask_invalid_arguments", new Dictionary<string, object?> { ["detail"] = result.Error }));
    }

    /// <summary>
    /// The refusal of a change on records of a set with one title (<see cref="LeavesTheRecordsOpen"/>) when nothing asks which
    /// one. The person answered no question about that set and the turn can ask one, so the model gets <c>ask_needed</c> once for
    /// each record set: it asks, or it sends the change again when the message already tells the records apart.
    /// </summary>
    private static IReadOnlyList<ChangeError> UnaskedDuplicates(ProcessUserChatCommand request,
        IReadOnlyList<ProposedChange> changes, IReadOnlySet<Guid> askRecords, ToolExecutionAccumulator results, bool complete)
    {
        var question = LastAssistantQuestion(request.History);
        var cardIds = LastAssistantOptionIds(request.History);
        var account = AccountHabits.Of(results.AllHabits);
        var owned = account.Habits.Where(habit => habit.UserId == request.UserId).ToDictionary(habit => habit.Id);
        var refused = new List<ChangeError>(MissingNamedRecords(request, changes, owned, results, complete));
        if (refused.Count > 0)
            return refused;
        foreach (var change in changes)
        {
            var named = NamedRecords(change.Arguments, owned);
            if (WrongAnsweredRecord(change, named, account, owned, request, results, question, cardIds) is { } wrong)
            {
                refused.Add(wrong);
                continue;
            }
            if ((CountQuestionRefusal(change, request, results) ?? UnnamedRecordRefusal(change, owned, request, results)) is { } unnamed)
            {
                refused.Add(unnamed);
                continue;
            }
            if ((ExistingTitleRefusal(change, owned, request, results) ?? DailyWordRefusal(change, request, results)) is { } create)
            {
                refused.Add(create);
                continue;
            }
            if (request.BlockAnswer is not null)
                continue;
            var shared = named.Select(id => HabitAppListOrder.SameTitleGroup(owned[id], account, HabitNameMatcher.TitleKey))
                .Where(group => group.Count > 1 && LeavesTheRecordsOpen(group, named, request.Message)
                    && !IsAskedInTurn(group, askRecords, results)
                    && !group.Where(habit => named.Contains(habit.Id)).All(habit => results.AnsweredTargetIds.Contains(habit.Id))
                    && !AsksAboutSet(group, question, cardIds))
                .SelectMany(group => group.Select(habit => habit.Id)).Distinct().ToArray();
            if (shared.Length == 0 || shared.All(results.AskNeededRefused.Contains))
                continue;
            results.AskNeededRefused.UnionWith(shared);
            refused.Add(new(change.Id, "arguments", ChangeListCompiler.AskNeeded,
                "Records with one title fit this change and nothing in this response asks which one. When the message, the conversation or the account does not tell them apart, send one ask with about set to the candidates and no change on them. Otherwise send this change again.",
                Candidates: [.. shared.Select(id => id.ToString())]));
        }
        return refused;
    }

    /// <summary>
    /// The refusal, once for each habit of a turn, of a log or a skip when the message asks how many times the person did that habit.
    /// "Conta quantas vezes completei Beber água" is a question, and the write answers nothing.
    /// </summary>
    private static ChangeError? CountQuestionRefusal(ProposedChange change, ProcessUserChatCommand request, ToolExecutionAccumulator results)
    {
        if (change.Kind is not ("bulk_log_habits" or "bulk_skip_habits") || request.BlockAnswer is not null || !AsksForACount().IsMatch(request.Message)
            || results.AllHabits.FirstOrDefault(habit => habit.UserId == request.UserId && HabitNameMatcher.MentionsTitle(request.Message, habit.Title)) is not { } asked
            || !results.OneHabitSummariesRefused.Add(asked.Id))
            return null;
        return new(change.Id, "arguments", ChangeListCompiler.CountAsked,
            "The message asks how many times the person did this habit, so it is a question. Call get_habit_metrics for the habit in records with the period of the message, and answer with that count. Send this change again only when the message also asks to record a completion.",
            Records: [NamedHabit.Of(asked)]);
    }

    /// <summary>
    /// The refusal, once for each record set of a turn, of an edit, a log or a skip by id whose habits the message does not name although
    /// it states a schedule or a clock time. Such a message asks for a new habit, and the call changes another habit in its place: "vou na
    /// academia de 2a 4a e 6a.. marca ai" logged Caminhada. A log or a skip of a whole set ("all of today") needs no name. A word
    /// of a title counts when it is equal to a word of the message, or when both have five letters or more and the same first
    /// five letters, so "caminhar" names Caminhada. A word that opens an activity with its own object names no habit, so "walk the dog"
    /// does not name Walk. A turn that answers a card or follows an earlier message
    /// holds no such refusal. A read before the edit does not name the habit: the model chose the words of the search.
    /// </summary>
    private static ChangeError? UnnamedRecordRefusal(ProposedChange change, IReadOnlyDictionary<Guid, Habit> owned,
        ProcessUserChatCommand request, ToolExecutionAccumulator results)
    {
        var records = change.Kind is "bulk_log_habits" or "bulk_skip_habits" && !HabitSetRequestScope.NamesEveryItem(request.Message);
        if (!records && change.Kind is not ("update_habit" or "bulk_update_habits")
            || request.BlockAnswer is not null || request.History is { Count: > 0 })
            return null;
        var habits = ChangeListCompiler.RecordIds(change.Arguments).Where(owned.ContainsKey).ToHashSet();
        if (habits.Count == 0 || habits.All(results.UnnamedRecordsRefused.Contains)
            || !StatedSchedule.NamesSchedule(request.Message) && !StatedTimeOfDay.StatesClockTime(request.Message))
            return null;
        if (NamedHabitWords.Name(request.Message, habits.Select(id => owned[id].Title)))
            return null;
        results.UnnamedRecordsRefused.UnionWith(habits);
        return new(change.Id, "arguments", ChangeListCompiler.RecordNotNamed,
            "The message does not name this habit. When the message describes an activity that no habit holds, send a create change for it. Send this change again only when the message means this habit by another name.");
    }

    /// <summary>
    /// The refusal, once for each habit of a turn, of a create of one habit whose title an open habit of the account already
    /// holds. "walk at 19:00 from now on" moves the habit Walk, and a create adds a second Walk in its place.
    /// </summary>
    private static ChangeError? ExistingTitleRefusal(ProposedChange change, IReadOnlyDictionary<Guid, Habit> owned,
        ProcessUserChatCommand request, ToolExecutionAccumulator results)
    {
        if (change.Kind is not ("create_habit" or "bulk_create_habits") || request.BlockAnswer is not null || request.History is { Count: > 0 }
            || NewTitle(change) is not { Length: > 0 } title)
            return null;
        var key = HabitNameMatcher.TitleKey(title);
        var existing = owned.Values.Where(habit => !habit.IsCompleted && HabitNameMatcher.TitleKey(habit.Title) == key).ToArray();
        if (existing.Length == 0 || existing.All(habit => results.ExistingTitlesRefused.Contains(habit.Id)))
            return null;
        results.ExistingTitlesRefused.UnionWith(existing.Select(habit => habit.Id));
        return new(change.Id, "arguments", ChangeListCompiler.TitleExists,
            "The account already holds a habit with this title. When the message gives that habit a new time, schedule or other value, send an update change for it. Send this create again only when the message asks for one more habit.",
            Candidates: [.. existing.Select(habit => habit.Id.ToString())]);
    }

    /// <summary>
    /// The refusal, once for each turn, of a create of two or more habits for a message of one activity and a closing word that
    /// says how often, such as "vitaminas de manha, diario". The word is the schedule, and the model also makes a journal of it.
    /// </summary>
    private static ChangeError? DailyWordRefusal(ProposedChange change, ProcessUserChatCommand request, ToolExecutionAccumulator results)
    {
        if (change.Kind != "bulk_create_habits" || results.DailyWordRefused || request.BlockAnswer is not null || request.History is { Count: > 0 }
            || change.Arguments.ValueKind != JsonValueKind.Object || !change.Arguments.TryGetProperty("habits", out var habits)
            || habits.ValueKind != JsonValueKind.Array || habits.GetArrayLength() < 2 || !StatedSchedule.ClosesOneActivityWithDaily(request.Message))
            return null;
        results.DailyWordRefused = true;
        return new(change.Id, "arguments", ChangeListCompiler.DailyWordIsSchedule,
            "The message names one activity, and its last word says that the activity repeats each day. That word names no second activity. Send this create again with that one habit and a daily schedule.");
    }

    private static string? NewTitle(ProposedChange change) =>
        OnlyNewHabit(change.Kind, change.Arguments) is { } habit ? JsonArgumentParser.GetOptionalString(habit, "title") : null;

    private static bool IsAskedInTurn(IReadOnlyList<Habit> group, IReadOnlySet<Guid> askRecords,
        ToolExecutionAccumulator results) =>
        group.Any(habit => askRecords.Contains(habit.Id) || results.AskedRecords.Contains(habit.Id));

    /// <summary>
    /// The refusal, once for each turn, of a list that holds only some of the habits that the message counts and names. The
    /// habit index shows part of a large account, so a model that writes from it leaves the other habits out. A list that declares
    /// itself complete (<paramref name="complete"/>) and deletes, logs or skips some habits has the same fault when the message names another habit by
    /// a word of its own title (<see cref="NamedHabitWords.NamedEachApart"/>): "apaga agua e caminhada" asks for both, and a search
    /// for one word holds only one. These changes take no value for each habit, so a habit that the message names has its place in them.
    /// </summary>
    private static IReadOnlyList<ChangeError> MissingNamedRecords(ProcessUserChatCommand request,
        IReadOnlyList<ProposedChange> changes, IReadOnlyDictionary<Guid, Habit> owned, ToolExecutionAccumulator results, bool complete)
    {
        if (results.MissingRecordsRefused || request.BlockAnswer is not null)
            return [];
        var named = HabitSetRequestScope.CountedSet(request.Message, [.. owned.Values]);
        var byWords = named.Count == 0 && complete;
        if (byWords)
            named = NamedHabitWords.NamedEachApart(request.Message, [.. owned.Values.Where(habit => !habit.IsCompleted)]);
        var set = named.Select(habit => habit.Id).ToHashSet();
        var overlapping = changes.Where(change => NamedRecords(change.Arguments, owned).Overlaps(set)).ToArray();
        var partial = overlapping.Where(change => !byWords || SetsOneOperationForTheSet(change)).ToArray();
        var held = overlapping.Concat(results.KeptChanges).SelectMany(change => NamedRecords(change.Arguments, owned)).ToHashSet();
        var missing = named.Where(habit => !held.Contains(habit.Id)).Select(NamedHabit.Of).ToArray();
        if (partial.Length == 0 || missing.Length == 0)
            return [];
        results.MissingRecordsRefused = true;
        return [.. partial.Select(change => new ChangeError(change.Id, "arguments", ChangeListCompiler.RecordsMissing,
            $"The message names {set.Count} habits and this response leaves out {missing.Length} of them, listed in records. Send one change that holds all {set.Count}. Send this change again only when the message excludes those records.",
            Records: missing))];
    }

    private static bool SetsOneOperationForTheSet(ProposedChange change) =>
        ChangeKinds.KindOf(change.Kind) is "bulk_delete_habits" or "bulk_log_habits" or "bulk_skip_habits";

    /// <summary>
    /// The records that a change names: each habit id of its arguments, and, when it names none but the shared destination,
    /// each record whose title the <c>search</c> of its filter matches, because the filter selects those records when the change runs.
    /// </summary>
    private static HashSet<Guid> NamedRecords(JsonElement arguments, IReadOnlyDictionary<Guid, Habit> owned)
    {
        var named = ChangeListCompiler.RecordIds(arguments).Where(owned.ContainsKey).ToHashSet();
        var destination = Guid.TryParse(StringProperty(arguments, SharedParentItems.Parent), out var parent) ? parent : (Guid?)null;
        if (named.Any(id => id != destination) || arguments.ValueKind != JsonValueKind.Object
            || !arguments.TryGetProperty("filter", out var filter) || StringProperty(filter, "search") is not { Length: > 0 } search)
            return named;
        named.UnionWith(owned.Values.Where(habit => HabitNameMatcher.Matches(habit.Title, search)).Select(habit => habit.Id));
        return named;
    }

    /// <summary>
    /// The refusal of a change on one record of a same-title set when the person already chose another record of that set:
    /// by a card answer, or by a typed answer that only names the place of a record ("the second one"). The error names
    /// the chosen record.
    /// </summary>
    private static ChangeError? WrongAnsweredRecord(ProposedChange change, IReadOnlySet<Guid> named,
        AccountHabits account, IReadOnlyDictionary<Guid, Habit> owned, ProcessUserChatCommand request,
        ToolExecutionAccumulator results, string? question, IReadOnlySet<string> cardIds)
    {
        var place = request.BlockAnswer is null && question is not null ? RecordPlaceAnswer.Of(request.Message) : null;
        if (named.Count == 0 || results.ChosenTargetIds.Count == 0 && place is null)
            return null;
        foreach (var record in named)
        {
            var group = HabitAppListOrder.SameTitleGroup(owned[record], account, HabitNameMatcher.TitleKey);
            if (group.Count < 2 || group.Count(habit => named.Contains(habit.Id)) != 1)
                continue;
            var answered = group.Where(habit => results.ChosenTargetIds.Contains(habit.Id)).ToArray();
            var chosen = answered.Length == 1 ? answered[0]
                : answered.Length == 0 && place is { } at && AsksAboutSet(group, question, cardIds)
                    ? group.ElementAtOrDefault(at == RecordPlaceAnswer.Last ? group.Count - 1 : at - 1) : null;
            if (chosen is not null && chosen.Id != record)
                return new(change.Id, "arguments", ChangeListCompiler.AnsweredRecord,
                    "The person chose another record of this set when answering the last question. Send this change again on the chosen record.",
                    Candidates: [chosen.Id.ToString()]);
        }
        return null;
    }

    private static bool AsksAboutSet(IReadOnlyList<Habit> group, string? question, IReadOnlySet<string> cardIds) =>
        group.Any(habit => cardIds.Contains(habit.Id.ToString()))
        || question is not null && CardLabel.Mentions(question, group[0].Title);

    /// <summary>
    /// The change names one record of the set, or several although the message names their title with no word for more than one
    /// record. A change that names no record of the set, or a record that shares its title with no other, leaves nothing open.
    /// </summary>
    private static bool LeavesTheRecordsOpen(IReadOnlyList<Habit> group, HashSet<Guid> named, string message) =>
        group.Count(habit => named.Contains(habit.Id)) switch
        {
            0 => false,
            1 => true,
            _ => HabitNameMatcher.MentionsTitle(message, group[0].Title) && !HabitSetRequestScope.NamesSeveral(message, group[0].Title)
        };

    /// <summary>
    /// The questions of the last assistant message, or <c>null</c> when it asks none. A recorded conversation keeps the plain
    /// reply in <see cref="ChatHistoryMessage.Content"/> and the typed ask texts in <see cref="ChatHistoryMessage.Ask"/>, so
    /// a tool payload never counts as a question.
    /// </summary>
    private static string? LastAssistantQuestion(IReadOnlyList<ChatHistoryMessage>? history)
    {
        if (history?.LastOrDefault() is not { Role: "assistant" } last)
            return null;
        if (!last.ServerOwned)
            return last.Content.Contains('?') ? last.Content : null;
        var blocks = last.Ask?.Texts ?? [];
        var questions = string.Join('\n', last.Content.Contains('?') ? blocks.Prepend(last.Content) : blocks);
        return questions.Length == 0 ? null : questions;
    }

    /// <summary>
    /// The option ids of the ask blocks of the last assistant message. A record card sets each id to its habit, and its labels
    /// are shortened titles, so the ids tell which records the card asked about.
    /// </summary>
    private static HashSet<string> LastAssistantOptionIds(IReadOnlyList<ChatHistoryMessage>? history) =>
        history?.LastOrDefault() is { Role: "assistant", ServerOwned: true, Ask.OptionIds: { } ids }
            ? [.. ids]
            : [];

    private static string? StringProperty(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static ToolCallOutcome TypedAskError(AiToolCall call, string code, IReadOnlyDictionary<string, object?>? details = null) =>
        new(TypedToolError(call, code, details), null, null, null, null, ChangeMeaning.IsError, FailureKey: code);

    private static IReadOnlyList<string>? AboutRecords(JsonElement args) =>
        args.ValueKind == JsonValueKind.Object && JsonArgumentParser.GetOptionalString(args, "form") == AiBlockKinds.Choice
        && args.TryGetProperty(AskTool.AboutArgument, out var about) && about.ValueKind == JsonValueKind.Array
            ? [.. about.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() ?? string.Empty : string.Empty)]
            : null;

    /// <summary>
    /// After the person answered a choice about records in this turn, a new question about the same records asks the same
    /// decision again. The typed error tells the model to prepare the preview from the answer.
    /// </summary>
    private static string? ChangePlanRepeatedDecisionError(IReadOnlyCollection<Guid> targetIds, ToolExecutionAccumulator results)
    {
        if (results.AnsweredTargetIds.Count == 0)
            return null;
        return targetIds.Any(results.AnsweredTargetIds.Contains)
            ? "The person already answered this decision, and the answer covers these records. Do not ask it again, from another side or as a confirmation. Prepare the change for the chosen record with the matching write tool."
            : null;
    }

    private static Guid[] AskTargetIds(AiBlockDefinition definition) =>
        [.. AskTargets(definition)
            .Select(target => Guid.TryParse(target, out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty)
            .Distinct()];

    private static IEnumerable<string> AskTargets(AiBlockDefinition definition) => definition.Form switch
    {
        AiBlockKinds.Choice => definition.Options.SelectMany(AiChoiceSelection.TargetsOf),
        _ => (definition.Questions ?? []).SelectMany(question => question.Options ?? []).Select(option => option.Id)
    };

    /// <summary>
    /// The refusal, once for each distinct question, of a question that the turn already answers. A yes or no question asks
    /// for the approval that the preview asks for. A question about records after the person answered the last question by
    /// the order of those records asks that decision again. A card that offers no habit of a set that the message splits
    /// settles nothing. The same question sent again is issued, except a yes or no question of a request that states its
    /// schedule, which gets that rule first. Both replies are recorded in
    /// https://github.com/thomasluizon/orbit-tickets/issues/2668
    /// </summary>
    private static (string Code, string Detail, IReadOnlyList<NamedHabit> Records)? SettledAskRefusal(AiBlockDefinition definition, JsonElement args,
        IReadOnlyCollection<Guid> targetIds, ProcessUserChatCommand request, ToolExecutionAccumulator results)
    {
        if (results.NamedItemsRefusals < MaxNamedItemsRefusals && AsksWhichOfTheNamedItems(definition, args, request))
        {
            results.NamedItemsRefusals++;
            return NamedItemsRefusal(request, results);
        }
        (string Code, string Detail, IReadOnlyList<NamedHabit> Records)? refusal = null;
        if (AsksYesOrNo(definition) && JsonArgumentParser.GetOptionalString(args, "draft_call_id") is null)
            refusal = (AskRefusalLedger.PreviewAsksApproval,
                "The preview already asks the person to approve. Prepare the change. Send this question again only when you cannot prepare it.", []);
        else if (request.BlockAnswer is null && LastAssistantQuestion(request.History) is not null
            && results.AllHabits.FirstOrDefault(habit => targetIds.Contains(habit.Id)) is { } record
            && HabitSetRequestScope.NamesMembersByOrder(request.Message, record.Title))
            refusal = (AskRefusalLedger.RepeatedDecision,
                "The person answered your last question and named the records by their order. Prepare the change from that answer. Send this question again only when the answer does not settle the records.", []);
        else if (AsksSetupBeforeAnyChange(definition, args, request, results))
            refusal = ("setup_before_change",
                "The image and the message hold the values of the new habit: write its create change from them now, and the preview lets the person edit every value. Send this question again only when the image and the message give no value for a required field.", []);
        else if (AskNamesNoRecordOfTheSplitSet(definition, args, request, results))
            refusal = ("ask_names_no_record",
                "The message splits the habits of one title into groups, and no option of this card selects one of those habits. When the message or the conversation tells which habits each action takes, write the change of each action now. Otherwise ask with form choice and about set to the IDs of those habits, and name the action in the question.", []);
        else if (SettledSameTitleRecords(definition, args, targetIds, request, results) is { Count: > 0 } members)
            refusal = (RecordAlreadyNamed,
                "The message tells which habits of this title it takes: each habit in records, and no other one. Write the change of the message on all of them now. The preview shows them and asks the person to approve, also when the message counts more habits than the account holds. Send this question again only when the message means other habits.",
                [.. members.Select(NamedHabit.Of)]);
        else if (NamedRecordsOfTheCard(definition, args, targetIds, request, results) is { Length: > 0 } named)
            refusal = (RecordAlreadyNamed, named.Length == 1
                ? "The message names this habit. Write the change on it now. Send this question again only when the message means another habit."
                : "The message names each of these habits. Write the change on all of them now. Send this question again only when the message means other habits.",
                [.. named.Select(NamedHabit.Of)]);
        else if (HabitsOfAnUnclearWord(definition, args, targetIds, request, results) is { Length: > 0 } meant)
            refusal = (RecordAlreadyNamed,
                "The message names these habits, so nothing is left to select. A word such as wipe, trash, clear, kill, limpar or zerar on a named habit means delete. Write the change of the message now: the preview shows it and asks for the approval. Send this question again only when the message holds no word for the change.",
                [.. meant.Select(NamedHabit.Of)]);
        else if (HabitOfAStatedNewName(definition, args, targetIds, request, results) is { Length: > 0 } renamed)
            refusal = (ValueAlreadyStated,
                "The message names this habit and gives the new name that a label of this card offers. Send the update of this habit now with that name as its title: the preview asks the person to approve. Send this question again only when the message means another name.",
                [.. renamed.Select(NamedHabit.Of)]);
        else if (AsksWhatTheRequestStates(definition, args, request, results))
            refusal = RequestStatesTheChange;
        if (refusal is not { } candidate)
            return null;
        if (results.AskRefusals.TryRefuse(AskRefusalKey.Create(candidate.Code, targetIds), targetIds))
            return candidate;
        return candidate.Code == AskRefusalLedger.PreviewAsksApproval && AsksWhatTheRequestStates(definition, args, request, results)
            && results.AskRefusals.TryRefuse(AskRefusalKey.Create(RequestIsComplete, targetIds), targetIds) ? RequestStatesTheChange
            : candidate.Code == AskRefusalLedger.RepeatedDecision ? AnsweredSplit(targetIds, request, results) : null;
    }

    /// <summary>
    /// The second and last refusal of a question about one same-title set, when the message takes a counted end of the set and an
    /// earlier message gives the other habits a new name. Both parts of the request are answered, so the refusal holds the records.
    /// </summary>
    private static (string Code, string Detail, IReadOnlyList<NamedHabit> Records)? AnsweredSplit(IReadOnlyCollection<Guid> targetIds,
        ProcessUserChatCommand request, ToolExecutionAccumulator results)
    {
        var record = results.AllHabits.First(habit => targetIds.Contains(habit.Id));
        var group = HabitAppListOrder.SameTitleGroup(record, AccountHabits.Of(results.AllHabits), HabitNameMatcher.TitleKey);
        var members = HabitSetRequestScope.SettledMembers(request.Message, record.Title, group);
        if (members.Count == 0 || !RenamedTitle.IsNamed(record.Title, PersonMessages(request), results.AllHabits.Select(habit => habit.Title))
            || !results.AskRefusals.TryRefuse(AskRefusalKey.Create(AnswerSplitsTheSet, targetIds), targetIds))
            return null;
        return (AskRefusalLedger.RepeatedDecision,
            "The person answered each part. The last message takes each habit in records. The other habits of this title get the new name that an earlier message gives. Write both changes in one response now: the preview shows each habit and asks for the approval.",
            [.. members.Select(NamedHabit.Of)]);
    }

    private const string AnswerSplitsTheSet = "answer_splits_the_set";

    private static (string Code, string Detail, IReadOnlyList<NamedHabit> Records) RequestStatesTheChange => (RequestIsComplete,
        "The request states its schedule. Write the change now. When the message means a habit of the person by another form of its name, such as caminhar for Caminhada, send the update of that habit. Otherwise send the create change with the default for each other value: the preview lets the person edit it. Never offer an existing habit for a new activity. Send this question again only when the message gives no title and means no habit.",
        []);

    private const string RequestIsComplete = "request_is_complete";
    private const string ValueAlreadyStated = "value_already_stated";
    private const string RecordAlreadyNamed = "record_already_named";

    /// <summary>
    /// A question about a value or a record although the request states its schedule and holds no word of a title of the
    /// person. Such a request creates a habit, or it means a habit by another form of its name. Either way the write is
    /// the answer, and the preview lets the person edit it. A one-time day states the schedule only for a question about the
    /// time of the task or of its reminder. A question whose options are the weekdays that the message names has its answer too,
    /// and so has a question about a time when the message states a clock time, also when the message names a habit. A question about a missing field of a draft, a check-in, a
    /// question after an answer or after a question of the assistant, and a turn that holds a preview stay.
    /// </summary>
    private static bool AsksWhatTheRequestStates(AiBlockDefinition definition, JsonElement args, ProcessUserChatCommand request,
        ToolExecutionAccumulator results)
    {
        var asksForAStatedValue = OffersOnlyStatedDays(definition, request.Message)
            || StatedTimeOfDay.StatesClockTime(request.Message) && AsksForATime(definition);
        var states = asksForAStatedValue || StatedSchedule.NamesSchedule(request.Message)
            || StatedSchedule.NamesOneDay(request.Message) && AsksForATime(definition);
        if (!states || !AsksBeforeAnyAnswer(definition, args, request, results))
            return false;
        if (asksForAStatedValue)
            return true;
        var words = HabitNameMatcher.Normalize(request.Message).Split(' ');
        return !results.AllHabits.Where(habit => habit.UserId == request.UserId)
            .Any(habit => HabitNameMatcher.Normalize(habit.Title).Split(' ').Any(word => word.Length > 2 && words.Contains(word)));
    }

    /// <summary>
    /// The card offers two or more habits of different titles, by their ids or by labels that equal their titles, and the
    /// message holds the full title of exactly one of them: that habit is the one that the person means. Returns it. A card
    /// that asks for the record and offers one habit has that answer too, when no other habit of the person has its title.
    /// A card has it too when the message holds the full title of each habit that the card offers, no title is a part of another one, and
    /// the message joins no names with "or" for a card that takes one habit.
    /// </summary>
    private static Habit[] NamedRecordsOfTheCard(AiBlockDefinition definition, JsonElement args, IReadOnlyCollection<Guid> targetIds,
        ProcessUserChatCommand request, ToolExecutionAccumulator results)
    {
        if (!AsksBeforeAnyAnswer(definition, args, request, results))
            return [];
        var labels = (definition.Form == AiBlockKinds.Choice
                ? definition.Options.Select(option => option.Label)
                : (definition.Questions ?? []).SelectMany(question => question.Options ?? []).Select(option => option.Label))
            .Select(HabitNameMatcher.TitleKey).ToHashSet(StringComparer.Ordinal);
        var offered = results.AllHabits.Where(habit => habit.UserId == request.UserId
            && (targetIds.Contains(habit.Id) || labels.Contains(HabitNameMatcher.TitleKey(habit.Title)))).ToArray();
        var titles = offered.Select(habit => HabitNameMatcher.TitleKey(habit.Title)).ToHashSet(StringComparer.Ordinal);
        var asksForTheRecord = JsonArgumentParser.GetOptionalString(args, "missing_input") is "record_selection" or "bulk_selection";
        var eachTitleIsOneHabit = titles.Count == results.AllHabits.Count(habit => habit.UserId == request.UserId
            && titles.Contains(HabitNameMatcher.TitleKey(habit.Title)));
        if (titles.Count < 2 && !(asksForTheRecord && eachTitleIsOneHabit))
            return [];
        var named = offered.Where(habit => HabitNameMatcher.MentionsTitle(request.Message, habit.Title)).ToArray();
        var takesAll = asksForTheRecord && eachTitleIsOneHabit && named.Length == offered.Length
            && !titles.Any(title => titles.Any(other => other != title && other.Contains(title, StringComparison.Ordinal)))
            && (JsonArgumentParser.GetOptionalBool(args, AskTool.SeveralArgument) == true
                || !HabitNameMatcher.Normalize(request.Message).Split(' ').Any(word => word is "or" or "ou"));
        return named.Length == 1 || takesAll ? named : [];
    }

    /// <summary>
    /// The habits of one repeated title that the message settles (<see cref="HabitSetRequestScope.SettledMembers"/>), when a card
    /// asks which of them to take. The title is the longest one that the message holds, so "Water - 710ml" wins over its parent Water.
    /// A message that also names a habit of a separate title keeps its question.
    /// </summary>
    private static IReadOnlyList<Habit> SettledSameTitleRecords(AiBlockDefinition definition, JsonElement args, IReadOnlyCollection<Guid> targetIds,
        ProcessUserChatCommand request, ToolExecutionAccumulator results)
    {
        if (!AsksBeforeAnyAnswer(definition, args, request, results)
            || JsonArgumentParser.GetOptionalString(args, "missing_input") is not ("record_selection" or "bulk_selection"))
            return [];
        var account = AccountHabits.Of(results.AllHabits);
        var named = account.Habits.Where(habit => habit.UserId == request.UserId && HabitNameMatcher.MentionsTitle(request.Message, habit.Title))
            .OrderByDescending(habit => HabitNameMatcher.TitleKey(habit.Title).Length).ToArray();
        if (named.Length < 2 || named.Any(habit => !HabitNameMatcher.TitleKey(named[0].Title).Contains(HabitNameMatcher.TitleKey(habit.Title), StringComparison.Ordinal)))
            return [];
        var group = HabitAppListOrder.SameTitleGroup(named[0], account, HabitNameMatcher.TitleKey);
        return group.Count < 2 || targetIds.Count > 0 && !group.Any(habit => targetIds.Contains(habit.Id))
            ? [] : HabitSetRequestScope.SettledMembers(request.Message, group[0].Title, group);
    }

    /// <summary>
    /// The habits that the message names by their full titles, when a card about the record offers no habit: it asks what a
    /// word of the message means, and the preview of the change shows that.
    /// </summary>
    private static Habit[] HabitsOfAnUnclearWord(AiBlockDefinition definition, JsonElement args, IReadOnlyCollection<Guid> targetIds,
        ProcessUserChatCommand request, ToolExecutionAccumulator results)
    {
        if (definition.Form != AiBlockKinds.Choice || targetIds.Count > 0
            || JsonArgumentParser.GetOptionalString(args, "missing_input") != "record_selection"
            || !AsksBeforeAnyAnswer(definition, args, request, results))
            return [];
        var own = results.AllHabits.Where(habit => habit.UserId == request.UserId).ToArray();
        var named = own.Where(habit => HabitNameMatcher.MentionsTitle(request.Message, habit.Title)).ToArray();
        return own.Any(habit => definition.Options.Any(option => CardLabel.Mentions(option.Label, habit.Title)))
            || named.Select(habit => HabitNameMatcher.TitleKey(habit.Title)).Distinct(StringComparer.Ordinal).Count() != named.Length ? [] : named;
    }

    /// <summary>
    /// The habit that a message renames when a card that offers no habit asks for the new name and one of its labels is words of the
    /// message, such as "walk is now run.. change the name" with the label Run. The message names exactly one open habit and holds a word
    /// for a new name, so the card asks what the message states. A label that is the title of a habit is no new name.
    /// </summary>
    private static Habit[] HabitOfAStatedNewName(AiBlockDefinition definition, JsonElement args, IReadOnlyCollection<Guid> targetIds,
        ProcessUserChatCommand request, ToolExecutionAccumulator results)
    {
        var message = HabitNameMatcher.Normalize(request.Message);
        if (targetIds.Count > 0 || !NewNameWord().IsMatch(message) || !AsksBeforeAnyAnswer(definition, args, request, results))
            return [];
        var own = results.AllHabits.Where(habit => habit.UserId == request.UserId && !habit.IsCompleted).ToArray();
        var named = own.Where(habit => HabitNameMatcher.MentionsTitle(request.Message, habit.Title)).ToArray();
        var titles = own.Select(habit => HabitNameMatcher.TitleKey(habit.Title)).ToHashSet(StringComparer.Ordinal);
        var labels = definition.Form == AiBlockKinds.Choice
            ? definition.Options.Select(option => option.Label)
            : (definition.Questions ?? []).SelectMany(question => question.Options ?? []).Select(option => option.Label);
        return named.Length == 1 && labels.Select(HabitNameMatcher.Normalize)
            .Any(label => label.Length > 0 && !titles.Contains(label) && $" {message} ".Contains($" {label} ", StringComparison.Ordinal)) ? named : [];
    }

    [GeneratedRegex(@"\b(?:renam\w+|renome\w+|names?|nomes?|call|chama\w*|titles?|titulos?)\b", RegexOptions.CultureInvariant)]
    private static partial Regex NewNameWord();

    /// <summary>
    /// A question of the form <c>choice</c> or <c>question</c> that no answer, no earlier question, no draft, no check-in and
    /// no preview of the turn explains.
    /// </summary>
    private static bool AsksBeforeAnyAnswer(AiBlockDefinition definition, JsonElement args, ProcessUserChatCommand request,
        ToolExecutionAccumulator results) =>
        request.BlockAnswer is null && definition.Form is AiBlockKinds.Choice or AiBlockKinds.Question
        && JsonArgumentParser.GetOptionalString(args, "missing_input") != "check_in"
        && JsonArgumentParser.GetOptionalString(args, "draft_call_id") is null
        && LastAssistantQuestion(request.History) is null && !results.Previews.HoldsChange;

    /// <summary>The <c>items_already_named</c> refusal. It holds the habits of a counted set, so the next call can be the write.</summary>
    private static (string Code, string Detail, IReadOnlyList<NamedHabit> Records) NamedItemsRefusal(
        ProcessUserChatCommand request, ToolExecutionAccumulator results)
    {
        var records = HabitSetRequestScope.CountedSet(request.Message, [.. results.AllHabits.Where(habit => habit.UserId == request.UserId)])
            .Select(NamedHabit.Of).ToArray();
        var source = records.Length > 0
            ? "The records are every habit that the request names, in its order. Make the one write call for all of them now from these records, with no lookup."
            : "The habit index may show only some of them: read the rest with the lookup tool, or use a filter. Make the one write call for all of them now.";
        return ("items_already_named",
            $"The request already names every item of this action, and the preview asks the person to approve. {source} Send this question again only when the request does not say which items.",
            records);
    }

    /// <summary>
    /// A bulk selection question although nothing is left to select: the message names the whole set, or it holds the name
    /// of every new habit that the pickList offers to create, or a word of its own for each of them. The preview is the one confirmation. A pickList to log or skip
    /// habits stays, because its items are the choice itself.
    /// </summary>
    private static bool AsksWhichOfTheNamedItems(AiBlockDefinition definition, JsonElement args, ProcessUserChatCommand request)
    {
        if (request.BlockAnswer is not null || definition.Action is "log_habits" or "skip_habits"
            || JsonArgumentParser.GetOptionalString(args, "missing_input") != "bulk_selection")
            return false;
        var created = definition.Action == "create_habits" ? definition.Items.Select(item => item.Label).ToArray() : [];
        return HabitSetRequestScope.NamesEveryItem(request.Message)
            || created.Length > 1 && created.Distinct(StringComparer.OrdinalIgnoreCase).Count() == created.Length
                && (created.All(label => HabitNameMatcher.MentionsTitle(request.Message, label)) || NamedHabitWords.NameEachApart(request.Message, created));
    }

    /// <summary>
    /// A question with labels about a value of a new habit (missing_input habit_setup or preference) in a message with an image,
    /// before any change of the turn and before a create returned missing_field. The image holds the values, and the options name
    /// no record, so the question asks what the preview lets the person edit. A message with no image keeps its question.
    /// habit_setup is always about a new habit. preference labels any input that only the person can give, so it counts only
    /// when the message names no existing habit and no read of the account ran in the turn.
    /// </summary>
    private static bool AsksSetupBeforeAnyChange(AiBlockDefinition definition, JsonElement args,
        ProcessUserChatCommand request, ToolExecutionAccumulator results)
    {
        if (request.ImageData is not { Length: > 0 } || request.BlockAnswer is not null
            || definition.Form is not (AiBlockKinds.Choice or AiBlockKinds.Question)
            || JsonArgumentParser.GetOptionalString(args, "draft_call_id") is not null
            || JsonArgumentParser.GetOptionalString(args, "missing_input") is not ("habit_setup" or "preference")
            || results.Previews.Prepared.Any())
            return false;
        if (JsonArgumentParser.GetOptionalString(args, "missing_input") == "preference" && (results.HasSuccessfulAccountRead
            || results.AllHabits.Any(habit => habit.UserId == request.UserId && HabitNameMatcher.MentionsTitle(request.Message, habit.Title))))
            return false;
        var targets = AskTargets(definition).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return !results.AllHabits.Any(habit => targets.Contains(habit.Id.ToString()));
    }

    /// <summary>
    /// The message names several habits of one title by count, by that title or by the title of their one parent, and the card offers
    /// none of them, so no answer to it can tell which habits the change takes. A question about a missing field of a draft stays.
    /// </summary>
    private static bool AskNamesNoRecordOfTheSplitSet(AiBlockDefinition definition, JsonElement args,
        ProcessUserChatCommand request, ToolExecutionAccumulator results)
    {
        if (request.BlockAnswer is not null || definition.Form is not (AiBlockKinds.Choice or AiBlockKinds.Question)
            || JsonArgumentParser.GetOptionalString(args, "draft_call_id") is not null)
            return false;
        var targets = AskTargets(definition).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var owned = results.AllHabits.Where(habit => habit.UserId == request.UserId).ToArray();
        return owned.GroupBy(habit => HabitNameMatcher.TitleKey(habit.Title))
            .Any(group => group.Count() > 2 && CountsHabitsOf(group, request.Message, owned)
                && !group.Any(habit => targets.Contains(habit.Id.ToString())));
    }

    private static bool CountsHabitsOf(IEnumerable<Habit> group, string message, IReadOnlyCollection<Habit> owned)
    {
        var parent = group.Select(habit => habit.ParentHabitId).Distinct().ToArray() is [{ } only] ? owned.FirstOrDefault(habit => habit.Id == only) : null;
        return new[] { group.First(), parent }.OfType<Habit>().Any(habit => HabitNameMatcher.MentionsTitle(message, habit.Title)
            && HabitSetRequestScope.NamesSeveralMembers(message, habit.Title));
    }

    private static bool OffersOnlyStatedDays(AiBlockDefinition definition, string message)
    {
        var labels = definition.Questions is [var only] ? (only.Options ?? []).Select(option => option.Label) : definition.Options.Select(option => option.Label);
        var days = labels.Select(StatedSchedule.NamedWeekdays).ToArray();
        return days.Length > 0 && days.All(named => named.Length == 1) && StatedSchedule.NamesEachWeekday(message, days.Select(named => named[0]));
    }

    private static bool AsksForATime(AiBlockDefinition definition) =>
        AskedTime().IsMatch(HabitNameMatcher.Normalize(string.Join(' ', (definition.Questions ?? []).Select(question => question.Prompt).Prepend(definition.Title))));

    [GeneratedRegex(@"\b(?:remind\w*|what time|lembr\w*|que horas|(?:que|qual) (?:o )?horario)\b", RegexOptions.CultureInvariant)]
    private static partial Regex AskedTime();

    private static bool AsksYesOrNo(AiBlockDefinition definition) => definition.Form switch
    {
        AiBlockKinds.Choice => IsYesAndNo(definition.Options.Select(option => option.Label)) || OffersToKeepTheRecord(definition),
        AiBlockKinds.Question => definition.Questions is [var only]
            && (only.Type == "yesNo" || IsYesAndNo((only.Options ?? []).Select(option => option.Label))),
        _ => false
    };

    /// <summary>A card with two answers, to do the change or to keep the record, asks for the approval of that change.</summary>
    private static bool OffersToKeepTheRecord(AiBlockDefinition definition) =>
        definition.Options.Count() == 2 && AskTargetIds(definition).Length == 0
        && definition.Options.Any(option => HabitNameMatcher.Normalize(option.Label).Split(' ')[0]
            is "keep" or "cancel" or "manter" or "mantem" or "cancelar" or "deixar");

    private static bool IsYesAndNo(IEnumerable<string> labels) =>
        labels.Select(HabitNameMatcher.Normalize).Order(StringComparer.Ordinal).ToArray() is ["no", "yes"] or ["nao", "sim"];

    /// <summary>
    /// The <c>about</c> list of a record card with each record of a same-title set that it names. A card that asks which
    /// records of a set the person means binds one option to each record of that set, so the answer can pick any of them,
    /// whatever the model listed. A list of fewer than 2 ids, and a set that does not fit a card, stay as listed, and an id
    /// that names no record is kept so the card still refuses it. A parent leaves the card when the message counts habits by the
    /// name of the parent and every other record is its child of one title: the count is about the children.
    /// </summary>
    private static IReadOnlyList<string> WholeSameTitleSets(IReadOnlyList<string> about, ProcessUserChatCommand request,
        ToolExecutionAccumulator results, IReadOnlyCollection<string> kinds)
    {
        var account = AccountHabits.Of(results.AllHabits);
        var owned = account.Habits.Where(habit => habit.UserId == request.UserId).ToDictionary(habit => habit.Id);
        var named = about.Select(id => Guid.TryParse(id, out var parsed) && owned.ContainsKey(parsed) ? owned[parsed] : null)
            .OfType<Habit>().ToArray();
        if (about.Distinct(StringComparer.OrdinalIgnoreCase).Count() < 2)
            return about;
        var sets = named.Select(habit => HabitAppListOrder.SameTitleGroup(habit, account, HabitNameMatcher.TitleKey)).ToArray();
        var whole = about.Concat(sets.Where(set => set.Count > 1).SelectMany(set => set).Select(habit => habit.Id.ToString()))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var limit = kinds.Contains(AiBlockKinds.Question, StringComparer.Ordinal) ? MaxQuestionRecords : MaxChoiceRecords;
        if (whole.Length > limit)
            return about;
        var parent = named.FirstOrDefault(habit => HabitNameMatcher.MentionsTitle(request.Message, habit.Title)
            && HabitSetRequestScope.NamesSeveralMembers(request.Message, habit.Title)
            && sets.Any(set => set.Count > 2 && set.Count == whole.Length - 1 && set.All(child => child.ParentHabitId == habit.Id)));
        return parent is null ? whole : [.. whole.Where(id => !string.Equals(id, parent.Id.ToString(), StringComparison.OrdinalIgnoreCase))];
    }

    private sealed record RecordsCardVerdict(AiBlockDefinition? Definition, ToolCallOutcome? Error);

    private static RecordsCardVerdict RecordsCard(AiToolCall call, IReadOnlyList<string> about, Guid userId,
        AccountHabits account, IReadOnlyCollection<string> kinds, bool portuguese, string message)
    {
        var ids = about.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var question = WhichToDelete(call, ids, account, portuguese, message) ?? JsonArgumentParser.GetOptionalString(call.Args, "question");
        if (string.IsNullOrWhiteSpace(question) || question.Length > 120 || ids.Length < 2)
            return new(null, TypedAskError(call, "ask_invalid_arguments",
                new Dictionary<string, object?> { ["detail"] = "A choice about records needs a question of 1 to 120 characters and at least 2 distinct records." }));
        var owned = account.Habits.Where(habit => habit.UserId == userId).ToDictionary(habit => habit.Id);
        var unknown = ids.Where(id => !Guid.TryParse(id, out var parsed) || !owned.ContainsKey(parsed)).ToArray();
        if (unknown.Length > 0)
            return new(null, TypedAskError(call, "unknown_record", new Dictionary<string, object?>
            {
                ["count"] = unknown.Length,
                ["forms"] = unknown.Select(IdForm).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray()
            }));
        var choice = kinds.Contains(AiBlockKinds.Choice, StringComparer.Ordinal);
        var form = kinds.Contains(AiBlockKinds.Question, StringComparer.Ordinal);
        if (!choice && !form)
            return new(null, TypedAskError(call, "ask_form_unsupported"));
        var limit = form ? MaxQuestionRecords : MaxChoiceRecords;
        if (ids.Length > limit)
            return new(null, TypedAskError(call, "too_many_candidates", new Dictionary<string, object?> { ["count"] = ids.Length, ["limit"] = limit }));

        var chosen = ids.Select(Guid.Parse).ToHashSet();
        var records = HabitAppListOrder.Order(account).Where(habit => chosen.Contains(habit.Id)).ToArray();
        var several = JsonArgumentParser.GetOptionalBool(call.Args, AskTool.SeveralArgument) == true
            || records.Select(record => HabitNameMatcher.TitleKey(record.Title)).Distinct().Count() == 1
            && HabitSetRequestScope.NamesSeveralMembers(message, records[0].Title);
        var freeText = JsonArgumentParser.GetOptionalBool(call.Args, "allowFreeText") == true;
        return choice && records.Length <= MaxChoiceRecords
            ? new(new AiBlockDefinition(AiBlockKinds.Choice, question,
                [.. records.Select(record => new AiBlockOption(record.Id.ToString(), CardLabel.Shorten(record.Title, CardLabel.ChoiceLabelMax), RecordDetail(record, account, owned, portuguese, 24)))],
                [], several, freeText), null)
            : new(new AiBlockDefinition(AiBlockKinds.Question, string.Empty, [], [],
                Questions: [new AiQuestion(RecordQuestionId, several ? "multipleChoice" : "singleChoice", question,
                    [.. records.Select(record => new AiQuestionOption(record.Id.ToString(),
                        RecordDetail(record, account, owned, portuguese, 37) is { } detail ? $"{CardLabel.Shorten(record.Title, CardLabel.QuestionTitleWithDetailMax)} ({detail})" : CardLabel.Shorten(record.Title, CardLabel.QuestionLabelMax)))], freeText)]), null);
    }

    /// <summary>
    /// The question of the server for a card about one same-title set, when the message deletes a count of that set and the
    /// question of the model names no action or two actions, so an answer could mean either. The question of the model stays
    /// when the message names a habit outside the set and its parent, because the delete can be about that habit.
    /// </summary>
    private static string? WhichToDelete(AiToolCall call, IReadOnlyCollection<string> ids, AccountHabits account, bool portuguese, string message)
    {
        var records = account.Habits.Where(habit => ids.Contains(habit.Id.ToString(), StringComparer.OrdinalIgnoreCase)).ToArray();
        if (records.Length < 2 || records.Select(record => HabitNameMatcher.TitleKey(record.Title)).Distinct().Count() > 1)
            return null;
        var title = records[0].Title;
        if (!HabitSetRequestScope.DeletesSeveralMembers(message, title)
            || HabitSetRequestScope.AsksForOneAction(JsonArgumentParser.GetOptionalString(call.Args, "question") ?? string.Empty, title)
            || account.Habits.Any(habit => !records.Contains(habit) && records.All(record => record.ParentHabitId != habit.Id)
                && HabitNameMatcher.MentionsTitle(message, habit.Title)))
            return null;
        return string.Format(CultureInfo.InvariantCulture, ErrorCopy.Resolve("chat.answer.askSameTitleDelete", portuguese),
            CardLabel.Shorten(title, MaxAskedTitle));
    }

    /// <summary>The form of an id that names no habit of the person: <c>guid</c>, <c>reference</c> (a short reference) or <c>text</c>. It holds no value of the id.</summary>
    private static string IdForm(string id) => Guid.TryParse(id, out _) ? "guid" : ReferenceCodes.IsReference(id) ? "reference" : "text";

    private static string? RecordDetail(Habit record, AccountHabits account, IReadOnlyDictionary<Guid, Habit> owned, bool portuguese, int max)
    {
        var parent = record.ParentHabitId is { } parentId && owned.TryGetValue(parentId, out var parentHabit) ? parentHabit.Title : null;
        var group = HabitAppListOrder.SameTitleGroup(record, account, HabitNameMatcher.TitleKey);
        var place = group.Count < 2 ? null : string.Format(CultureInfo.InvariantCulture,
            portuguese ? "{0}º de {1}" : "{0} of {1}", group.ToList().FindIndex(habit => habit.Id == record.Id) + 1, group.Count);
        return (parent, place) switch
        {
            (null, null) => null,
            (null, _) => place,
            (_, null) => CardLabel.Shorten(parent, max),
            _ => $"{CardLabel.Shorten(parent, Math.Max(1, max - place.Length - 2))}, {place}"
        };
    }
}
