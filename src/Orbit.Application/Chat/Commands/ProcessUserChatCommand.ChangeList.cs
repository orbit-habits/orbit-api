using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Orbit.Application.Chat.Models;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Common;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat.Commands;

public partial class ProcessUserChatCommandHandler
{
    /// <summary>
    /// The records of an <c>ask</c> with every descendant and ancestor of each: a change on a record of the same
    /// hierarchy waits for the answer, as a change on a record of the question does.
    /// </summary>
    private static HashSet<Guid> WithHierarchy(HashSet<Guid> records, IReadOnlyList<Orbit.Domain.Entities.Habit> habits)
    {
        var children = habits.ToLookup(habit => habit.ParentHabitId);
        var parents = habits.ToDictionary(habit => habit.Id, habit => habit.ParentHabitId);
        var held = new HashSet<Guid>(records);
        foreach (var habit in habits.Where(habit => records.Contains(habit.Id)))
        {
            held.UnionWith(HabitHierarchy.SelfAndDescendants(habit, children).Select(item => item.Id));
            for (var parentId = habit.ParentHabitId; parentId is Guid id && held.Add(id); parentId = parents.GetValueOrDefault(id)) { }
        }
        return held;
    }

    /// <summary>
    /// One round of the <c>ai_change_plan</c> path. A list with an error holds nothing and returns every error in one
    /// typed list, and an earlier preview stays. The model gets two repair rounds; a third failed list ends the turn
    /// with no preview. The list after the last round ends the turn with what it holds and makes no model call. The changes of an incomplete list join the next list that leaves them out. A refusal that a repair cannot fix ends it with the explanation of that refusal.
    /// </summary>
    private async Task<ToolRoundResult> ProcessChangeListRoundAsync(AiResponse response, ProcessUserChatCommand request,
        ChatContext context, ToolExecutionAccumulator results, int iteration, string? language,
        Func<AiStreamEvent, Task>? streamSink, CancellationToken ct)
    {
        var calls = WithTheEditOfAnExistingHabit(WithTheCountOfOneHabit(response.ToolCalls!, request, results), request, results);
        response = response with { ToolCalls = calls };
        LogToolCallingIteration(logger, iteration, calls.Count);
        var changeCalls = calls.Where(IsChangeListCall).ToArray();
        var ask = calls.FirstOrDefault(call => call.Name == "ask");
        var newOnly = LogsOnlyNewHabits(changeCalls, request, results);
        var proposed = ChangesOf(changeCalls, ask, newOnly);
        var emptyEdits = proposed.Where(EmptyEdits.IsEmpty).ToArray();
        var changes = proposed.Except(emptyEdits).ToArray();
        var askDecision = await DecideRoundAskAsync(ask, request, results, ct);
        var askRecords = AskRecordsOf(askDecision, results.AllHabits);
        var others = calls.Where(call => !changeCalls.Contains(call) && call.Name != "ask")
            .OrderBy(call => ai.ToolRegistry.GetTool(call.Name)?.Order ?? int.MaxValue);
        AiToolCall[] writes = [];
        List<AiToolCall> ordered = [];
        var outcomes = new Dictionary<string, ToolCallOutcome>(StringComparer.Ordinal);
        var mark = results.Previews.MarkList();
        results.ClearRoundResolution(hasChanges: changes.Length > 0);
        string[] duplicates = [.. results.PendingDuplicateNames];
        (Guid?, string)[] titles = [.. results.ProposedHabitNames];
        var messages = PersonMessages(request);
        string[] habitTitles = [.. results.AllHabits.Select(habit => habit.Title)];
        var compiled = await new ChangeListCompiler(ai.ToolRegistry).CompileAsync(request.UserId, changes, askRecords,
            async (runnable, token) =>
            {
                writes = ProactiveProposal.PrepareRound([.. runnable.Select(ChangeKinds.Dispatch)], request.Message, request.ClientContext,
                    request.ImageData is { Length: > 0 });
                ordered = [.. others.Concat(writes).Select(NormalizeExecutionArguments)];
                foreach (var (id, outcome) in await ExecuteToolCallsAsync(ordered, request, results, language, token))
                    outcomes[id] = outcome;
                return [.. writes.Select(call => ChangeResultOf(call, outcomes[call.Id]))];
            },
            execution.PendingOperationStore, ct,
            withdraw: prepared => results.Previews.WithdrawListAsync(request.UserId, execution.PendingOperationStore, mark,
                [.. prepared.Select(preview => preview.Id)]),
            refused: AskEnabled(request, context)
                ? UnaskedDuplicates(request, changes, askRecords, results, DeclaresComplete(response, changeCalls))
                : [],
            earlier: () => EarlierPreviewsOfTurn(results),
            indexed: SiblingTitleDisambiguator.IndexGroups(context.PromptHabits, habit => context.TodayFacts.DoneTodayIds.Contains(habit.Id)),
            checkedSplits: results.CheckedSplits,
            kept: ask is null ? results.KeptChanges : [],
            owed: newOnly ? WithoutLogs(OwedBeside(ask, results)) : OwedBeside(ask, results),
            personMessages: messages,
            storedTitles: askDecision is { WillIssue: true } ? null : habitTitles,
            typedMessage: TypedThisTurn(request).LastOrDefault(),
            countDeletes: request.BlockAnswer is null,
            habitTitles: habitTitles);
        changes = [.. changes, .. compiled.Joined];
        if (ask is null)
        {
            results.KeptChanges = compiled.Kept;
            results.OwedActions = compiled.Owed;
        }
        var errors = WithOwedEdits(compiled.Errors, changes, emptyEdits, askDecision, results);
        if (errors.Count > 0)
        {
            results.ListErrorCodes = [.. errors.Select(error => error.Code)];
            results.RefusedDeleteCount |= results.ListErrorCodes.Any(ChangeListCompiler.IsDeleteCountError);
            HoldNothing(writes, outcomes, errors, results);
            results.ProposedHabitNames.IntersectWith(titles);
            results.PendingDuplicateNames.IntersectWith(duplicates);
            results.RefusedChanges.AddRange(changes);
            MarkListFailed(request, results, language);
            LogChangeListNotPrepared(logger, iteration, request.CorrelationId ?? string.Empty, ErrorCodesOf(errors));
        }
        else if (changes.Length > 0)
        {
            results.ChangesNotPrepared = false;
            results.ServerFailedWrite = false;
            results.ListErrorCodes = [];
            await BuildChangePlanAsync(request, results, changeCalls, changes, compiled.Results);
        }
        await RecordRoundAskAsync(askDecision, errors, ordered, outcomes, request, results, ct);
        RecordUnpreparedChanges(changes, emptyEdits, compiled.Waiting, errors, outcomes);

        var traced = ordered.Where(call => writes.All(write => write.Id != call.Id))
            .Concat(changes.Concat(emptyEdits).Select(change => new AiToolCall(change.Kind, change.Id, change.Arguments))).ToArray();
        RecordToolRound(response with { ToolCalls = traced }, ordered, outcomes, results, isCorrection: false);
        RecordReadOfferIntents(response, request, results);
        results.CapturePreviewDiscussionText(response.TextMessage);

        if (EndsTurn(results, iteration))
            return new ToolRoundResult(new AiResponse());
        if (BulkNoChangesMessage(results, language) is { } noChanges)
            return new ToolRoundResult(new AiResponse { TextMessage = noChanges });
        if (await EndsWithAskAsync(response, ordered, outcomes, request, context, results, ct))
            return new ToolRoundResult(response with { ToolCalls = null, ReportedTokenCount = 0, RequestBudgetTokenCount = 0 });
        var toolResults = ChangeListToolResults(calls, changes, outcomes, errors);
        if (errors.Count == 0 && (CanCompleteChangeList(WithoutEdits(response, emptyEdits), changeCalls.Length - emptyEdits.Length, changes, compiled)
            || changeCalls.Length == 0 && await CanCompleteToolRoundAsync(response, request, context, results, iteration, ordered, outcomes, toolResults, ct)))
        {
            ct.ThrowIfCancellationRequested();
            return new ToolRoundResult(response with { ToolCalls = null, ReportedTokenCount = 0, RequestBudgetTokenCount = 0 });
        }

        ct.ThrowIfCancellationRequested();
        var continued = await Model.ContinueWithToolResultsAsync(response.ConversationContext!, toolResults, streamSink, ct);
        if (continued.IsSuccess)
            return new ToolRoundResult(continued.Value);
        LogContinueWithToolResultsFailed(logger, continued.Error);
        if (await RecoverBudgetDeniedContinuationAsync(continued.ErrorCode, request, results, language, ct) is { } recovery)
            return new ToolRoundResult(recovery);
        return new ToolRoundResult(response, ProviderError: new AppError(
            continued.ErrorCode ?? ErrorMessages.AiUnavailable.Code, continued.Error));
    }

    /// <summary>
    /// The list after the last round, or a third failed list. Only a list with an error raises the failed count and sets
    /// <see cref="ToolExecutionAccumulator.ChangesNotPrepared"/>, and that round ends the turn, so no list error is checked here.
    /// </summary>
    private static bool EndsTurn(ToolExecutionAccumulator results, int iteration) =>
        iteration > ChatTurnLimits.MaxToolIterations
        || results.ChangesNotPrepared && results.FailedChangeLists > ChatTurnLimits.MaxChangeListRepairs;

    /// <summary>
    /// Runs the whole change list, or the question, that the response after the last round holds, with no further model
    /// call, as the last step of a tool loop runs its calls before the step limit stops it:
    /// https://github.com/vercel/ai/blob/main/packages/ai/src/generate-text/generate-text.ts
    /// </summary>
    private async Task<AiResponse> RunLastChangeListAsync(AiResponse response, ProcessUserChatCommand request,
        ChatContext context, ToolExecutionAccumulator results, int iteration, string? language, CancellationToken ct) =>
        iteration >= ChatTurnLimits.MaxToolIterations && results.ChangesNotPrepared
        && !response.IsTruncated && response.ToolCalls is { } calls
        && calls.All(call => call.Name == "ask" || IsChangeListCall(call))
        && (calls.Any(call => call.Name == "ask") || TerminalWriteDirective.IsComplete(response))
            ? (await ProcessChangeListRoundAsync(HoldToOfferedHabit(response, request, results), request, context, results,
                iteration + 1, language, null, ct)).Response
            : response;

    /// <summary>
    /// Empty edits join the errors of the list when they are all that the response changes and the turn holds no question and no
    /// change of an earlier round, so the change that the person asked for is still owed. An earlier preview stays as it is.
    /// </summary>
    private static IReadOnlyList<ChangeError> WithOwedEdits(IReadOnlyList<ChangeError> errors, IReadOnlyList<ProposedChange> changes,
        IReadOnlyList<ProposedChange> emptyEdits, ChangePlanAskDecision? ask, ToolExecutionAccumulator results) =>
        changes.Count > 0 || ask is { WillIssue: true } || results.Previews.HoldsChange || results.ActionResults.Count > 0
            ? errors
            : [.. errors, .. emptyEdits.Select(EmptyEdits.ErrorOf)];

    /// <summary>The actions that an earlier refused list owes this list. Beside an <c>ask</c> an action can wait for the answer, so none is owed.</summary>
    private static IReadOnlyList<string> OwedBeside(AiToolCall? ask, ToolExecutionAccumulator results) =>
        ask is null ? results.OwedActions : [];

    /// <summary>
    /// The messages of the person in this conversation, oldest first: the user messages of the history, then the message of
    /// the turn. A card answer is the text of the card, so only the words that the person typed into the card count.
    /// </summary>
    private static IReadOnlyList<string> PersonMessages(ProcessUserChatCommand request) =>
        [.. (request.History ?? []).Where(message => message.Role == ChatHistoryMessage.UserRole).Select(message => message.Content),
            .. TypedThisTurn(request)];

    private static IEnumerable<string> TypedThisTurn(ProcessUserChatCommand request) =>
        request.BlockAnswer is { } answer
            ? (answer.Answers ?? []).Select(value => value.FreeText).Append(answer.FreeText).OfType<string>()
            : [request.Message];

    /// <summary>
    /// The change, the argument and the code of each error, with no message: a message can hold a record id or a title.
    /// </summary>
    private static string ErrorCodesOf(IReadOnlyList<ChangeError> errors) =>
        string.Join(", ", errors.Select(error => $"{error.Change}:{error.Path}:{error.Code}{(error.Actions is { } actions ? $"({string.Join('+', actions)})" : string.Empty)}"));

    [LoggerMessage(EventId = 33, Level = LogLevel.Warning,
        Message = "Change list of round {Iteration} of request {RequestId} held nothing: {Errors}")]
    private static partial void LogChangeListNotPrepared(ILogger logger, int iteration, string requestId, string errors);

    private static HashSet<Guid> AskRecordsOf(ChangePlanAskDecision? decision, IReadOnlyList<Orbit.Domain.Entities.Habit> habits) =>
        decision is { WillIssue: true }
            ? WithHierarchy(ChangeListCompiler.RecordIds(decision.Call.Args).ToHashSet(), habits)
            : [];

    private static ToolCallOutcome RememberAskedRecords(IReadOnlySet<Guid> askRecords, ToolCallOutcome outcome,
        ToolExecutionAccumulator results)
    {
        if (outcome.ToolResult.Success)
            results.AskedRecords.UnionWith(askRecords);
        return outcome;
    }

    private async Task RecordRoundAskAsync(ChangePlanAskDecision? decision, IReadOnlyList<ChangeError> errors,
        List<AiToolCall> ordered, Dictionary<string, ToolCallOutcome> outcomes, ProcessUserChatCommand request,
        ToolExecutionAccumulator results, CancellationToken ct)
    {
        if (decision is null)
            return;
        ordered.Add(decision.Call);
        if (decision.Refusal is { } refusal)
        {
            outcomes[decision.Call.Id] = refusal;
            return;
        }
        if (errors.Count > 0)
        {
            outcomes[decision.Call.Id] = TypedChangeOutcome(
                new ProposedChange(decision.Call.Id, decision.Call.Name, decision.Call.Args),
                ChangeListCompiler.NotPrepared, new { error = ChangeListCompiler.NotPrepared, errors });
            return;
        }
        using var phase = ChatTurnTimer.Measure(ChatPhase.ToolCall);
        outcomes[decision.Call.Id] = RememberAskedRecords(AskRecordsOf(decision, results.AllHabits),
            await IssueChangePlanAskAsync(decision, request, results, ct), results);
    }

    /// <summary>
    /// The changes of one response. Beside an <c>ask</c>, an action can wait for the answer, so the changes declare none. A list
    /// that can log only the habit that it creates (<see cref="LogsOnlyNewHabits"/>) declares no log and no skip.
    /// </summary>
    private static ProposedChange[] ChangesOf(IReadOnlyList<AiToolCall> changeCalls, AiToolCall? ask, bool newOnly) =>
        [.. changeCalls.SelectMany(ChangeDeclarations.Read)
            .Select(change => NamedRecordSelector.Narrow(ask is not null ? change with { Actions = null }
                : newOnly ? change with { Actions = WithoutLogs(change.Actions ?? []) } : change))];

    private static IReadOnlyList<string> WithoutLogs(IReadOnlyList<string> actions) => [.. actions.Where(action => action is not ("log" or "skip"))];

    /// <summary>
    /// True when the response only creates habits and the message names no stored habit and no set of them. "vou na academia de 2a 4a e 6a..
    /// marca ai" asks to write the habit down, and the model can also declare a log for it. A habit that waits for its confirmation has no
    /// record to log, so that action is not missing. After an earlier message the words can point at a habit of that message.
    /// </summary>
    private static bool LogsOnlyNewHabits(IReadOnlyList<AiToolCall> changeCalls, ProcessUserChatCommand request, ToolExecutionAccumulator results) =>
        changeCalls.Count > 0 && changeCalls.All(call => ChangeDeclarations.HoldsAction(call.Name, "create"))
        && request.BlockAnswer is null && request.History is not { Count: > 0 }
        && !HabitSetRequestScope.NamesEveryItem(request.Message)
        && !NamedHabitWords.Name(request.Message, results.AllHabits.Select(habit => habit.Title));

    /// <summary>
    /// The previews that the earlier change lists of this turn hold, each with the kind of its write, so one request
    /// holds each record in one change only across its rounds.
    /// </summary>
    private static IReadOnlyList<HeldPreview> EarlierPreviewsOfTurn(ToolExecutionAccumulator results) =>
        [.. results.Previews.Prepared.Where(preview => results.PendingWriteCalls.ContainsKey(preview.Id))
            .Select(preview => new HeldPreview(results.PendingWriteCalls[preview.Id].ToolName, preview))];

    private string ChangeListInstruction() => ChangeDeclarations.Instruction();

    /// <summary>
    /// The declarations of the <c>ai_change_plan</c> path: each read tool, <c>ask</c> and <c>revise_pending_changes</c> as
    /// before on this path, and one tool for each change kind. <c>present_plan</c> is not declared.
    /// </summary>
    private List<object> ChangeListDeclarations(IReadOnlyList<Orbit.Application.Chat.Tools.IAiTool> tools,
        AgentClientContext? client, ChatContext context, bool composition)
    {
        var declarations = tools.Where(tool => tool.IsReadOnly).Select(tool => (object)new
        {
            name = tool.Name,
            description = context.Policy.ToolDescription(tool),
            parameters = context.Policy.ToolSchema(tool, client, composition)
        }).ToList();
        var kinds = tools.Where(ChangeKinds.IsKind).OrderBy(tool => tool.Name, StringComparer.Ordinal).ToArray();
        declarations.AddRange(kinds.Select(tool => (object)new
        {
            name = tool.Name,
            description = context.Policy.ToolDescription(tool),
            parameters = DecorateChatToolSchema(tool, ChangeDeclarations.WithListArguments(tool.Name, tool.GetParameterSchema()), client, composition)
        }));
        return declarations;
    }

    /// <summary>
    /// A call of the change list: each call of a change kind, of a write tool or of an unknown tool. A write tool that is no change kind gets <c>unknown_kind</c> from the compiler.
    /// </summary>
    private bool IsChangeListCall(AiToolCall call) => call.Name != "ask"
        && (ChangeDeclarations.IsChangeCall(call, ai.ToolRegistry)
            || ai.ToolRegistry.GetTool(call.Name) is not { IsReadOnly: true });

    /// <summary>
    /// The preview or the typed error of one change, from the outcome of its write tool call. The <see cref="ToolCallOutcome.Meaning"/>
    /// decides alone, except that the missing field of a new habit comes first. A success with no preview is no error only when
    /// the outcome says that it needs no change.
    /// </summary>
    internal static ChangeResult ChangeResultOf(AiToolCall call, ToolCallOutcome outcome)
    {
        if (outcome.ToolResult.Payload is HabitSetupMissingFieldResult missing)
            return new(call.Id, null, new ChangeError(call.Id, missing.MissingField, ChangeListCompiler.MissingField,
                $"The new habit {missing.Title} needs a value for {missing.MissingField}."));
        return outcome.Meaning switch
        {
            ChangeMeaning.HoldsPreview when outcome.PendingOperation is { } preview => new(call.Id, preview, null),
            ChangeMeaning.NeedsNoChange => new(call.Id, null, null),
            ChangeMeaning.HoldsPreview or ChangeMeaning.IsError => new(call.Id, null, outcome.TypedError
                ?? ChangeListCompiler.ErrorOf(call.Id, outcome.OperationResult, outcome.ToolResult, outcome.FailureKey)),
            _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome.Meaning, "A change outcome states one meaning.")
        };
    }

    /// <summary>True when each change call of the response declares that the list covers the entire request.</summary>
    private static bool DeclaresComplete(AiResponse response, IReadOnlyCollection<AiToolCall> changeCalls) =>
        changeCalls.Count > 0 && TerminalWriteDirective.IsComplete(response with { ToolCalls = [.. changeCalls] });

    /// <summary>
    /// Marks the turn as failed for the record. A list that only <see cref="ChangeListCompiler.CountAsked"/> refused is no failure: the
    /// message is a question, and the read that follows answers it.
    /// </summary>
    private static void MarkListFailed(ProcessUserChatCommand request, ToolExecutionAccumulator results, string? language)
    {
        if (results.ListErrorCodes.Any(code => code != ChangeListCompiler.CountAsked))
            results.Recording?.MarkFailed(request, language, results.ListErrorCodes);
    }

    /// <summary>
    /// The turn holds nothing of a change list with an error. Each change returns the error list with no card, and the
    /// clarification of a create with a missing field stays for an <c>ask</c>. A list that failed only on a refusal
    /// (<see cref="IsRefusal"/>) does not mark the turn as not prepared, and neither does a list that only <see cref="ChangeListCompiler.CountAsked"/>
    /// refused: the message asks a question, so no change is owed and the read that follows gives the answer. The one split check of a list, and the first list of
    /// the turn that only lacks an action, are no failure, so they leave the repair rounds. A limit refusal keeps its operation result.
    /// </summary>
    private static void HoldNothing(IReadOnlyList<AiToolCall> writes, Dictionary<string, ToolCallOutcome> outcomes,
        IReadOnlyList<ChangeError> errors, ToolExecutionAccumulator results)
    {
        var lacksAction = errors.All(error => error.Code == ChangeListCompiler.ActionMissing);
        if (lacksAction ? results.MissingActionReturned : errors.Any(error => error.Code != ChangeListCompiler.CheckSplit))
            results.FailedChangeLists++;
        results.MissingActionReturned |= lacksAction;
        results.ServerFailedWrite |= writes.Any(call => outcomes.TryGetValue(call.Id, out var failed)
            && failed.OperationResult is { Status: AgentOperationStatus.Failed, ErrorCode: null or ErrorCodes.InternalServerError });
        results.ChangesNotPrepared = !errors.All(error => error.Code == ChangeListCompiler.CountAsked || writes.Any(call => call.Id == error.Change
            && outcomes.TryGetValue(call.Id, out var outcome) && IsRefusal(outcome.OperationResult)));
        foreach (var call in writes)
            outcomes[call.Id] = new ToolCallOutcome(new AiToolCallResult(call.Name, call.Id, false, null, null,
                ChangeListCompiler.NotPrepared, new { error = ChangeListCompiler.NotPrepared, errors }),
                null, outcomes[call.Id].OperationResult is { ErrorCode: ErrorCodes.HabitLimitReached } limit ? limit : null, null, null,
                ChangeMeaning.IsError, FailureKey: ChangeListCompiler.NotPrepared);
    }

    /// <summary>
    /// A write that the habit limit refused, or that a plan, feature or policy check denied. Sending the request again
    /// cannot change it. The ownership check is no refusal: a corrected id can pass it.
    /// </summary>
    private static bool IsRefusal(AgentOperationResult? operation) => operation is not null && !IsOwnershipWriteDenial(operation)
        && (operation is { Status: AgentOperationStatus.Failed, ErrorCode: ErrorCodes.HabitLimitReached }
            || operation.Status is AgentOperationStatus.Denied or AgentOperationStatus.UnsupportedByPolicy);

    private static ToolCallOutcome TypedChangeOutcome(ProposedChange change, string code, object payload) => new(
        new AiToolCallResult(change.Kind, change.Id, false, null, null, code, payload), null, null, null, null, ChangeMeaning.IsError, FailureKey: code);

    /// <summary>
    /// A change list ends the turn with its previews alone when it covers the whole request: the response holds only
    /// change calls that declare completion, no change waits for an answer, and the list prepared a preview.
    /// </summary>
    private static bool CanCompleteChangeList(AiResponse response, int changeCalls,
        IReadOnlyList<ProposedChange> changes, ChangeListOutcome compiled) =>
        changeCalls == response.ToolCalls!.Count && changes.Count > 0 && compiled.Waiting.Count == 0
        && compiled.Previews.Count > 0 && TerminalWriteDirective.IsComplete(response);

    /// <summary>The outcome of each change that ran no write: an empty edit, a change that waits for an answer, and a change of a refused list.</summary>
    private static void RecordUnpreparedChanges(IReadOnlyList<ProposedChange> changes, IReadOnlyList<ProposedChange> emptyEdits,
        IReadOnlyList<ChangeError> waitingChanges, IReadOnlyList<ChangeError> errors, Dictionary<string, ToolCallOutcome> outcomes)
    {
        foreach (var edit in emptyEdits)
        {
            var result = EmptyEdits.ResultOf(edit, leftOut: changes.Count > 0 && errors.Count == 0);
            outcomes[edit.Id] = new ToolCallOutcome(result, null, null, null, null, ChangeMeaning.IsError, FailureKey: result.Error);
        }
        foreach (var waiting in waitingChanges)
            outcomes[waiting.Change] = TypedChangeOutcome(changes.First(change => change.Id == waiting.Change), waiting.Code,
                new { error = waiting.Code, errors = new[] { waiting } });
        foreach (var change in changes.Where(change => !outcomes.ContainsKey(change.Id)).ToArray())
            outcomes[change.Id] = TypedChangeOutcome(change, ChangeListCompiler.NotPrepared,
                new { error = ChangeListCompiler.NotPrepared, errors });
    }

    /// <summary>The response without its empty edits, so their completion flag does not count.</summary>
    private static AiResponse WithoutEdits(AiResponse response, IReadOnlyList<ProposedChange> emptyEdits) =>
        emptyEdits.Count == 0 ? response
            : response with { ToolCalls = [.. response.ToolCalls!.Where(call => emptyEdits.All(edit => edit.Id != call.Id))] };

    /// <summary>
    /// The results that the model gets for one response: the result of each call.
    /// </summary>
    private static List<AiToolCallResult> ChangeListToolResults(IReadOnlyList<AiToolCall> calls,
        IReadOnlyList<ProposedChange> changes, IReadOnlyDictionary<string, ToolCallOutcome> outcomes, IReadOnlyList<ChangeError> errors)
    {
        var results = new List<AiToolCallResult>(calls.Count);
        foreach (var call in calls)
        {
            results.Add(outcomes.TryGetValue(call.Id, out var outcome)
                ? outcome.ToolResult with { Name = call.Name, Id = call.Id }
                : new AiToolCallResult(call.Name, call.Id, false, null, null, ChangeListCompiler.NotPrepared,
                    new { error = ChangeListCompiler.NotPrepared, errors }));
        }
        return results;
    }

    /// <summary>
    /// The plan block of a change list with two or more previews. The model gives the title; the server builds each step
    /// from its change: the titles of the records in its preview, and a link to that preview.
    /// </summary>
    private static async Task BuildChangePlanAsync(ProcessUserChatCommand request, ToolExecutionAccumulator results,
        IReadOnlyList<AiToolCall> changeCalls, IReadOnlyList<ProposedChange> changes, IReadOnlyList<ChangeResult> prepared)
    {
        var previews = prepared.Where(result => result.Preview is not null).ToArray();
        if (results.Recording is not { Plan: null } recording || previews.Length < 2
            || ChangeDeclarations.PlanTitle(changeCalls) is not { } title || !AiPlan.IsShortText(title))
            return;
        var steps = previews.Select((result, index) => new AiPlanStep((index + 1).ToString(CultureInfo.InvariantCulture),
            StepText(result.Preview!), "pending", changes.First(change => change.Id == result.ChangeId).Kind, "approval",
            ToolCallId: result.ChangeId, PendingOperationId: result.Preview!.Id)).ToArray();
        var created = AiPlan.Create(title, steps);
        if (created.IsFailure)
            return;
        recording.Plan = created.Value;
        if (request.StreamSink is { } sink)
            await sink(new("plan", Plan: recording.Plan));
    }

    /// <summary>
    /// The text of one plan step: the titles of the records in its preview, in preview order, as many whole titles as
    /// fit in 40 characters. A longer first title is cut to 40 characters.
    /// </summary>
    internal static string StepText(PendingAgentOperation preview)
    {
        var names = (preview.Items ?? []).Select(item => new string([.. item.EntityName.Where(character => !char.IsControl(character))]).Trim())
            .Where(name => name.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        if (names.Length == 0)
            return string.Empty;
        var text = names[0].Length <= 40 ? names[0] : names[0][..40].TrimEnd();
        foreach (var name in names.Skip(1))
        {
            if (text.Length + 2 + name.Length > 40) break;
            text += ", " + name;
        }
        return text;
    }
}
