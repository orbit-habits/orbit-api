using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Orbit.Application.Chat.Models;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Application.Habits.Commands;
using Orbit.Domain.Common;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat.Commands;

public partial class ProcessUserChatCommandHandler
{
    private async Task<ToolLoopResult> RunToolRoundsAsync(
        AiResponse initialResponse,
        ProcessUserChatCommand request,
        ChatContext context,
        ToolExecutionAccumulator executionResults,
        string? language,
        Func<AiStreamEvent, Task>? aiStreamSink,
        CancellationToken cancellationToken)
    {
        var aiResponse = initialResponse;
        var iteration = 0;
        long totalReportedTokens = initialResponse.ReportedTokenCount;
        long totalBudgetTokens = initialResponse.RequestBudgetTokenCount ?? initialResponse.ReportedTokenCount;
        var unmetered = context.EnabledFeatureFlags.Contains(FeatureFlagKeys.AiEvalUnmetered, StringComparer.Ordinal);
        var tokenBudgetExceeded = !unmetered && totalBudgetTokens > AppConstants.MaxAiRequestTotalTokens;
        var hadToolFailure = false;
        var hasUnexecutedCalls = aiResponse.HasToolCalls;
        var corrections = new ToolFreeCorrections();
        ICallCorrection? correction = null;
        await RecordModelOfferDismissalsAsync(aiResponse, request, cancellationToken);

        if (tokenBudgetExceeded)
            LogAiRequestTokenCeilingReached(logger, totalReportedTokens, totalBudgetTokens, AppConstants.MaxAiRequestTotalTokens, iteration);

        var unproved = await EndsWithNoAnswerAsync(aiResponse, request, context, executionResults, corrections, cancellationToken);
        while ((aiResponse.HasToolCalls || RequiresToolFreeRound(aiResponse, request, context, executionResults, corrections, unproved)) && !aiResponse.IsTruncated
            && iteration < ChatTurnLimits.MaxToolIterations && !tokenBudgetExceeded)
        {
            if (IsCompleteAnswer(aiResponse, executionResults, corrections, unproved, out var answer))
            {
                aiResponse = aiResponse with { TextMessage = answer, ConversationContext = null };
                break;
            }
            iteration++;
            if (request.StreamSink is not null)
                await request.StreamSink(ChatStreamEvent.Round(iteration));

            hasUnexecutedCalls = false;
            var roundResult = !aiResponse.HasToolCalls
                ? await CorrectToolFreeAnswerAsync(aiResponse, request, context, executionResults, corrections,
                    iteration, totalBudgetTokens, unproved, cancellationToken)
                : await context.Policy.ProcessRoundAsync(this, HoldToOfferedHabit(aiResponse, request, executionResults),
                    request, context, executionResults, iteration, totalBudgetTokens, correction, language, aiStreamSink, cancellationToken);

            if (roundResult.ProviderError is not null)
                return new ToolLoopResult(aiResponse, iteration, tokenBudgetExceeded, hadToolFailure, roundResult.ProviderError);

            aiResponse = roundResult.Response;
            await RecordModelOfferDismissalsAsync(aiResponse, request, cancellationToken);
            correction = roundResult.Correction;
            hasUnexecutedCalls = aiResponse.HasToolCalls;
            if (roundResult.HadToolFailure)
            {
                hadToolFailure = true;
                break;
            }

            totalReportedTokens += roundResult.Response.ReportedTokenCount;
            totalBudgetTokens += roundResult.Response.RequestBudgetTokenCount ?? roundResult.Response.ReportedTokenCount;
            tokenBudgetExceeded = !unmetered && totalBudgetTokens > AppConstants.MaxAiRequestTotalTokens;
            if (tokenBudgetExceeded)
                LogAiRequestTokenCeilingReached(logger, totalReportedTokens, totalBudgetTokens, AppConstants.MaxAiRequestTotalTokens, iteration);
            unproved = await EndsWithNoAnswerAsync(aiResponse, request, context, executionResults, corrections, cancellationToken);
        }

        aiResponse = await RunLastChangeListAsync(aiResponse, request, context, executionResults, iteration, language, cancellationToken);
        hasUnexecutedCalls &= aiResponse.HasToolCalls;
        if (hasUnexecutedCalls && executionResults.EvalTrace is { } remainingTrace)
        {
            foreach (var call in aiResponse.ToolCalls!)
                remainingTrace.Record(call, null, null, ai.ToolRegistry.GetTool(call.Name) is IMcpOnlyAiTool);
        }

        if (correction is not null)
        {
            hadToolFailure = true;
            aiResponse = await MessageResponseAsync(request.UserId, executionResults, language);
        }

        return ValidateTerminalAnswer(new ToolLoopResult(
            aiResponse,
            iteration,
            tokenBudgetExceeded,
            hadToolFailure,
            executionResults.RequiresCreationProposal ? ErrorMessages.AiUnavailable : null), request, context, executionResults);
    }

    private static bool MustFailToolTurn(ProcessUserChatCommand request, ToolLoopResult result) =>
        result.ProviderError is not null || (request.BlockAnswer is not null && (result.HadToolFailure || result.FinalResponse.HasToolCalls));

    private bool HasSucceededWrite(ToolExecutionAccumulator results) =>
        results.OperationResults.Any(operation => operation.Status == AgentOperationStatus.Succeeded
            && ai.ToolRegistry.GetTool(operation.OperationId) is { IsReadOnly: false });

    /// <summary>
    /// Keeps the current previews of a turn whose last continuation failed. The answer of a withdrawn turn is final, so
    /// no recovery replaces it.
    /// </summary>
    private async Task<ToolLoopResult> RecoverOutcomeContinuationAsync(ProcessUserChatCommand request,
        ToolExecutionAccumulator results, ToolLoopResult loop, string? language, CancellationToken cancellationToken)
    {
        if (request.BlockAnswer is not null || results.RequiresCreationProposal || results.RequestNotPrepared)
            return loop;
        if (loop.TokenBudgetExceeded && await RecoverBudgetOutcomeAsync(request, results, language, cancellationToken) is { } recovery)
            return loop with { FinalResponse = recovery, ProviderError = null };
        if (loop.ProviderError is null)
            return loop;
        foreach (var pending in results.PendingOperations.ToArray())
            if (!await IsCurrentPendingOutcomeAsync(request.UserId, pending, results, cancellationToken))
                results.SupersedePendingOperation(pending.Id);
        if (results.PendingOperations.Count == 0
            && (loop.ProviderError.Code != ErrorCodes.AiEmptyResponse || !HasSucceededWrite(results)))
            return loop;
        return loop with { FinalResponse = new AiResponse(), ProviderError = null };
    }

    /// <summary>
    /// Answers a turn that <see cref="MustFailToolTurn"/> fails, with a fallback answer or with the failure. The selection
    /// question shows no preview of the turn, so the turn first withdraws what it prepared, and no later turn finds it
    /// open and unseen. Each earlier preview stays as it was.
    /// </summary>
    private async Task<Result<ChatResponse>> CompleteFailedToolTurnAsync(ProcessUserChatCommand request,
        ChatContext context, ToolExecutionAccumulator results, ToolLoopResult loop, CancellationToken ct)
    {
        using var phase = ChatTurnTimer.Measure(ChatPhase.Composition);
        if (results.RequiresCreationProposal)
            return Result.Failure<ChatResponse>(loop.ProviderError is { Code: not ErrorCodes.AiEmptyResponse } creationError
                ? creationError : ErrorMessages.AiUnavailable);
        if (results.PendingSelection is { } selection && results.AskBlock is null)
        {
            await results.Previews.WithdrawAsync(request.UserId, execution.PendingOperationStore);
            var cards = SelectionQuestion(selection, context.Language, request.ClientContext?.SupportsParts == true);
            return Result.Success(new ChatResponse(cards.AiMessage, [], results.OperationResults,
                CorrelationId: request.CorrelationId, Parts: cards.Parts));
        }
        if (request.BlockAnswer is null && loop.ProviderError is { } error)
        {
            if (error.Code == ErrorCodes.AiEmptyResponse && CanRecoverReadAnswer(request, results))
                return Result.Success(await RecoverReadAnswerAsync(request, context, results, ct));
            if (await context.Policy.RecoverExplicitHeadingsAsync(this, request, context, Result.Failure<AiResponse>(error), results, ct) is { } headings)
                return headings;
        }
        if (CanCompleteComposition(request, context, results))
            return Result.Success(CompleteCompositionWithoutNarrative(request, context, results));
        if (request.BlockAnswer is null && HasOnlySuccessfulRankingReads(results))
            return Result.Success(CompleteRankingWithoutNarrative(request, context, results));
        if (request.BlockAnswer is null && HasOnlySuccessfulFocusedReads(results))
            return Result.Success(CompleteFocusedReadsWithoutNarrative(request, context, results));
        return Result.Failure<ChatResponse>(loop.ProviderError ?? ErrorMessages.AiUnavailable);
    }

    private sealed record ToolLoopResult(
        AiResponse FinalResponse,
        int Iterations,
        bool TokenBudgetExceeded,
        bool HadToolFailure,
        AppError? ProviderError = null);

    /// <summary>
    /// Processes one iteration of AI tool calls: orders them, executes each, and sends results
    /// back to the AI. Returns the next AI response, or null if continuation failed.
    /// </summary>
    private async Task<ToolRoundResult> ProcessActionCallsAsync(
        AiResponse aiResponse,
        ProcessUserChatCommand request,
        ChatContext context,
        ToolExecutionAccumulator executionResults,
        int iteration,
        long totalBudgetTokens,
        ICallCorrection? correction,
        string? language,
        Func<AiStreamEvent, Task>? aiStreamSink,
        CancellationToken cancellationToken,
        IReadOnlyList<AiToolCallResult> planResults)
    {
        LogToolCallingIteration(logger, iteration, aiResponse.ToolCalls!.Count);

        var orderedCalls = OrderCallsForAsk(ProactiveProposal.PrepareRound(aiResponse.ToolCalls!, request.Message, request.ClientContext,
            request.ImageData is { Length: > 0 }), context.UserHabits);
        await StartPlanCallsAsync(orderedCalls, request, executionResults);
        var outcomesByCallId = correction switch
        {
            DeniedWriteCorrection deniedWrites => await ExecuteDeniedWriteCorrectionsAsync(orderedCalls, deniedWrites, request,
                executionResults, language, cancellationToken),
            RejectedCallCorrection rejected => await ExecuteCorrectionsAsync(orderedCalls, rejected, request, executionResults, cancellationToken),
            _ => await ExecuteToolCallsAsync(orderedCalls, request, executionResults, language, cancellationToken)
        };
        NoteReferenceWrites(outcomesByCallId.Values);
        if (correction is null)
            ReplaceResentDeniedWrites(orderedCalls, outcomesByCallId, executionResults);
        await CompletePlanCallsAsync(outcomesByCallId, request, executionResults);
        var toolResults = RecordToolRound(aiResponse, orderedCalls, outcomesByCallId, executionResults, correction is not null);
        RecordReadOfferIntents(aiResponse, request, executionResults);
        executionResults.CapturePreviewDiscussionText(aiResponse.TextMessage);
        var holdsChange = executionResults.Previews.HoldsChange;
        var hadToolFailure = OutcomesThatCanFailTheRound(request, outcomesByCallId.Values, executionResults)
            .Any(outcome => IsToolFailure(outcome, holdsChange));

        if (correction is not null)
            return correction.HasUnresolvedFailures
                ? new ToolRoundResult(await MessageResponseAsync(request.UserId, executionResults, language), HadToolFailure: true)
                : new ToolRoundResult(new AiResponse());

        if (BulkNoChangesMessage(executionResults, language) is { } noChanges)
            return new ToolRoundResult(new AiResponse { TextMessage = noChanges });

        if (await EndsWithAskAsync(aiResponse, orderedCalls, outcomesByCallId, request, context, executionResults, cancellationToken))
            return new ToolRoundResult(aiResponse with { ToolCalls = null, ReportedTokenCount = 0, RequestBudgetTokenCount = 0 });

        if (await CanCompleteToolRoundAsync(aiResponse, request, context, executionResults, iteration,
            orderedCalls, outcomesByCallId, toolResults, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new ToolRoundResult(aiResponse with { ToolCalls = null, ReportedTokenCount = 0, RequestBudgetTokenCount = 0 });
        }

        if (hadToolFailure && (HasReadCorrectionCandidate(executionResults)
            || !IsDeclaredTerminalReadRound(aiResponse, request, context, iteration)))
        {
            if (await TryRecoverFreshCreateAsync(aiResponse, orderedCalls, outcomesByCallId, toolResults,
                request, context, executionResults, iteration, totalBudgetTokens, language, cancellationToken) is { } recovered)
                return recovered;
            correction = HasCorrectionAllowance(request, context, iteration, totalBudgetTokens)
                ? ChooseCorrection(request, executionResults.CorrectionOccurrences, holdsChange) : null;
            if (correction is null)
                return new ToolRoundResult(await MessageResponseAsync(request.UserId, executionResults, language), HadToolFailure: true);
            OfferCorrections(toolResults, outcomesByCallId, correction);
        }

        foreach (var skipped in aiResponse.ToolCalls!.Where(call => toolResults.All(result => result.Id != call.Id)))
            toolResults.Add(executionResults.Policy.Failed(skipped, "withheld_beside_ask",
                "This call was withheld while ask was unresolved. Continue the original request using the ask result; prepare only changes whose inputs are resolved."));
        RefreshAskSchema(aiResponse.ConversationContext, request, context, executionResults);
        toolResults.AddRange(planResults);
        cancellationToken.ThrowIfCancellationRequested();
        var continueResult = await Model.ContinueWithToolResultsAsync(aiResponse.ConversationContext!, toolResults,
            correction is null ? aiStreamSink : null, cancellationToken);
        if (continueResult.IsFailure)
        {
            LogContinueWithToolResultsFailed(logger, continueResult.Error);
            if (correction is not null)
                return new ToolRoundResult(await MessageResponseAsync(request.UserId, executionResults, language), HadToolFailure: true);
            if (await RecoverBudgetDeniedContinuationAsync(continueResult.ErrorCode, request, executionResults, language, cancellationToken) is { } recovery)
                return new ToolRoundResult(recovery);
            return new ToolRoundResult(aiResponse, ProviderError: new AppError(
                continueResult.ErrorCode ?? ErrorMessages.AiUnavailable.Code, continueResult.Error));
        }

        if (correction is RejectedCallCorrection { IsReadOnly: true } reads && !continueResult.Value.HasToolCalls
            && !continueResult.Value.IsTruncated && reads.CanOmitReads(executionResults))
        {
            reads.OmitReads(executionResults);
            correction = null;
            hadToolFailure = false;
        }

        return new ToolRoundResult(continueResult.Value,
            HadToolFailure: hadToolFailure && correction is null,
            Correction: correction);
    }

    /// <summary>
    /// A write that the ownership check turned down is a tool failure with one correction only beside a change of the
    /// turn (<see cref="TurnPreviewLedger.HoldsChange"/>), which it would leave half done. A denial with no change beside
    /// it keeps the base path: the model reads and sends the write again, or answers in its own words.
    /// </summary>
    private static bool IsToolFailure(ToolCallOutcome outcome, bool holdsChange) =>
        IsOwnershipReadDenial(outcome) || holdsChange && IsOwnershipWriteDenial(outcome)
        || outcome.OperationResult is { Status: AgentOperationStatus.Failed } operation && operation.ErrorCode != ErrorCodes.HabitLimitReached;

    private AiToolCall NormalizeExecutionArguments(AiToolCall call) => ai.ToolRegistry.GetTool(call.Name) is { } tool
        ? call with
        {
            Args = OptionalToolArguments.OmitOptionalNulls(
            tool.IsReadOnly ? TerminalReadDirective.ExecutionArguments(ProactiveProposal.ForModelCall(call.Args)) : TerminalWriteDirective.ExecutionArguments(ProactiveProposal.ForModelCall(call.Args)), tool.GetParameterSchema())
        }
        : call;

    private bool CanCompleteWriteRound(AiResponse response, IReadOnlyList<AiToolCall> calls,
        IReadOnlyDictionary<string, ToolCallOutcome> outcomes, ToolExecutionAccumulator results) =>
        TerminalWriteDirective.IsComplete(response) && calls.Count == response.ToolCalls!.Count
        && results.PendingOperations.Count > 0
        && calls.All(call => ai.ToolRegistry.GetTool(call.Name)?.IsReadOnly == false
            && outcomes.TryGetValue(call.Id, out var outcome)
            && (outcome.PendingOperation is { Items.Count: > 0 } || results.MergedCallIds.Contains(call.Id)));

    private async Task<bool> CanCompleteToolRoundAsync(AiResponse response, ProcessUserChatCommand request, ChatContext context,
        ToolExecutionAccumulator results, int iteration, IReadOnlyList<AiToolCall> calls,
        IReadOnlyDictionary<string, ToolCallOutcome> outcomes, IReadOnlyList<AiToolCallResult> toolResults,
        CancellationToken cancellationToken) =>
        CanCompleteStartingStepRound(response, calls, outcomes)
        || CanCompleteVerificationRound(request, calls, outcomes)
        || CanCompleteWriteRound(response, calls, outcomes, results)
        || await CanCompleteRevisionRoundAsync(response, request, results, calls, outcomes, cancellationToken)
        || CanCompleteReadRound(response, request, context, results, iteration, calls, outcomes, toolResults);

    private bool CanCompleteReadRound(AiResponse response, ProcessUserChatCommand request, ChatContext context,
        ToolExecutionAccumulator results, int iteration, IReadOnlyList<AiToolCall> calls,
        IReadOnlyDictionary<string, ToolCallOutcome> outcomes, IReadOnlyList<AiToolCallResult> toolResults) =>
        IsDeclaredTerminalReadRound(response, request, context, iteration)
        && results.PendingSelection is null
        && !(iteration == 1 && results.Policy.ChangePlan && AsksToChangeANamedHabit(request, results))
        && calls.All(call => HasDeclaredReadPurpose(call, request))
        && calls.All(call => ai.ToolRegistry.GetTool(call.Name)?.IsReadOnly == true)
        && calls.Count == response.ToolCalls!.Count
        && outcomes.Count == calls.Count && toolResults.Count == calls.Count && toolResults.All(result => result.Success)
        && results.PendingOperations.Count == 0 && results.ActionResults.Count == 0
        && CanCompleteComposition(request, context, results);

    private bool IsDeclaredTerminalReadRound(AiResponse response, ProcessUserChatCommand request,
        ChatContext context, int iteration) =>
        iteration >= 1 && UsesComposition(request, context) && request.BlockAnswer is null
        && TerminalReadDirective.IsComplete(response)
        && response.ToolCalls!.All(call => ai.ToolRegistry.GetTool(call.Name)?.IsReadOnly == true);

    private async Task<AiResponse?> RecoverBudgetDeniedContinuationAsync(string? errorCode, ProcessUserChatCommand request,
        ToolExecutionAccumulator results, string? language, CancellationToken cancellationToken)
    {
        if (errorCode != "AI_DAILY_BUDGET_EXCEEDED" || request.BlockAnswer is not null)
            return null;
        return await RecoverBudgetOutcomeAsync(request, results, language, cancellationToken);
    }

    private async Task<AiResponse?> RecoverBudgetOutcomeAsync(ProcessUserChatCommand request,
        ToolExecutionAccumulator results, string? language, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var hasSavedActions = results.ActionResults.Any(action => action.Status == ActionStatus.Success
            && action.Params is not { Count: <= 0 } and not { Partial: true, Count: null }
            && results.OperationResults.Any(operation => operation.Status == AgentOperationStatus.Succeeded
                && ai.ToolRegistry.GetTool(operation.OperationId) is { IsReadOnly: false }
                && ToolNameToPascalCase(operation.OperationId) == action.Type
                && operation.TargetId == action.EntityId?.ToString()));
        var invalidPending = new List<PendingAgentOperation>();
        foreach (var pending in results.PendingOperations.ToArray())
            if (!await IsCurrentPendingOutcomeAsync(request.UserId, pending, results, cancellationToken))
                invalidPending.Add(pending);
        if (!hasSavedActions && invalidPending.Count == results.PendingOperations.Count)
            return null;
        foreach (var pending in invalidPending)
            results.SupersedePendingOperation(pending.Id);
        results.HasBudgetRecovery = true;
        return new AiResponse { TextMessage = CommittedWriteMessage(language, hasSavedActions) };
    }

    private async Task<bool> IsCurrentPendingOutcomeAsync(Guid userId, PendingAgentOperation pending,
        ToolExecutionAccumulator results, CancellationToken cancellationToken)
    {
        if (pending.Items is not { Count: > 0 } || pending.ChangeTargetCount is not > 0
            || string.IsNullOrWhiteSpace(pending.PreviewFingerprint)
            || !results.PendingWriteCalls.TryGetValue(pending.Id, out var bound)
            || !await execution.PendingOperationStore.IsAwaitingConfirmationAsync(userId, pending.Id, cancellationToken))
            return false;
        var stored = await execution.PendingOperationStore.GetExecutionAsync(userId, pending.Id, cancellationToken);
        return stored is { RequiresReproposal: false, Surface: AgentExecutionSurface.Chat }
            && stored.OperationId == bound.ToolName
            && stored.CapabilityId == pending.CapabilityId
            && stored.ConfirmationRequirement == pending.ConfirmationRequirement
            && stored.PreviewFingerprint == pending.PreviewFingerprint;
    }

    private List<AiToolCallResult> RecordToolRound(AiResponse response, IReadOnlyList<AiToolCall> orderedCalls,
        IReadOnlyDictionary<string, ToolCallOutcome> outcomesByCallId, ToolExecutionAccumulator executionResults,
        bool isCorrection)
    {
        var toolResults = new List<AiToolCallResult>(orderedCalls.Count);
        executionResults.CompositionRounds.Add(orderedCalls.Where(call => outcomesByCallId.ContainsKey(call.Id)).ToArray());
        if (executionResults.EvalTrace is { } evalTrace)
        {
            foreach (var call in response.ToolCalls!)
            {
                outcomesByCallId.TryGetValue(call.Id, out var outcome);
                evalTrace.Record(call, outcome?.ToolResult, outcome?.TraceStatus ?? outcome?.OperationResult?.Status,
                    ai.ToolRegistry.GetTool(call.Name) is IMcpOnlyAiTool);
            }
        }


        foreach (var call in orderedCalls)
        {
            if (!outcomesByCallId.TryGetValue(call.Id, out var outcome))
                continue;
            if (executionResults.Recording is { Enabled: true } recording)
            {
                recording.ToolResults.Add(outcome.ToolResult);
                recording.ToolCalls.Add(new ConversationToolCall(call.Id, call.Name, call.Args.Clone(),
                    outcome.ToolResult.Success, outcome.ToolResult.Error));
            }
            if (outcome.OperationResult?.ReadBlock is { } queryRead)
                executionResults.QueryReads[call.Id] = queryRead;
            toolResults.Add(outcome.ToolResult);
            executionResults.ToolResults.Add(outcome.ToolResult);
            executionResults.Add(
                call.Name,
                outcome.ActionResult,
                outcome.OperationResult,
                outcome.PolicyDenial,
                outcome.PendingOperation);
            if (!isCorrection && (ai.ToolRegistry.GetTool(call.Name)?.IsReadOnly != true
                || IsStartingStepCall(call) || IsOwnershipReadDenial(outcome)))
                executionResults.CorrectionOccurrences.Add(new CorrectionOccurrence(call, outcome));
            if (IsRefusedWrite(call, outcome))
                executionResults.RefusedWrites.Add(new CorrectionOccurrence(call, outcome));
            else if (PreparesWrite(outcome) && ai.ToolRegistry.GetTool(call.Name) is { IsReadOnly: false })
                executionResults.PreparedWrites.Add(new CorrectionOccurrence(call, outcome));
        }

        CompleteCreationProposal(response, outcomesByCallId, executionResults);

        return toolResults;
    }

    private static bool HasCorrectionAllowance(ProcessUserChatCommand request, ChatContext context, int iteration, long totalBudgetTokens) =>
        iteration < ChatTurnLimits.MaxToolIterations
        && (context.EnabledFeatureFlags.Contains(FeatureFlagKeys.AiEvalUnmetered, StringComparer.Ordinal)
            || totalBudgetTokens < AppConstants.MaxAiRequestTotalTokens)
        && request.ConfirmationToken is null;

    internal sealed record ToolRoundResult(
        AiResponse Response,
        bool HadToolFailure = false,
        AppError? ProviderError = null,
        ICallCorrection? Correction = null);

    private async Task<AiResponse> MessageResponseAsync(Guid userId, ToolExecutionAccumulator results, string? language) => new()
    {
        TextMessage = await FailedTurnMessageAsync(userId, results, language)
    };

    /// <summary>
    /// The answer of a turn that stops on a failed call. A turn whose failed operations are all reads keeps the tool
    /// failure copy. Any other one names what the person must change or a fault of ours, and says whether an earlier
    /// preview still waits.
    /// </summary>
    private async Task<string> FailedTurnMessageAsync(Guid userId, ToolExecutionAccumulator results, string? language)
    {
        if (!results.OperationResults.Any(IsUnsettledWrite) && results.OperationResults.Any(operation =>
            operation.Status is AgentOperationStatus.Failed or AgentOperationStatus.Denied))
            return ToolFailureMessage(language);
        await results.Previews.ReadEarlierPreviewsAsync(userId, execution.PendingOperationStore);
        return RequestNotPreparedMessage(results, language);
    }

    private async Task EndFailedTurnAsync(Guid userId, ToolExecutionAccumulator results, string? language)
    {
        var answer = await FailedTurnMessageAsync(userId, results, language);
        results.SanitizeFailedActions(answer);
        results.FailedWriteAnswer = results.OperationResults.Any(IsUnsettledWrite) ? answer : null;
    }

    private static string ToolFailureMessage(string? language) =>
        ErrorCopy.Resolve("chat.answer.toolFailure", LocaleHelper.IsPortuguese(language));

    private static string CommittedWriteMessage(string? language, bool hasSavedActions) =>
        LocaleHelper.IsPortuguese(language)
            ? hasSavedActions
                ? "Salvei as mudanças listadas aqui, mas não consegui terminar minha resposta."
                : "Não consegui terminar minha resposta, e nada muda até você aprovar."
            : hasSavedActions
                ? "I saved the changes listed here, but I couldn't finish my reply."
                : "I couldn't finish my reply, and nothing changes until you approve.";

    /// <summary>
    /// Executes a round's tool calls, dispatching the read-only subset concurrently (each on its
    /// own DI scope for DbContext isolation) and the write subset sequentially on the ambient
    /// scope in <c>Order</c>. Returns every outcome keyed by tool-call id so the caller can
    /// reassemble results deterministically, independent of task-completion timing.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, ToolCallOutcome>> ExecuteToolCallsAsync(
        List<AiToolCall> orderedCalls,
        ProcessUserChatCommand request,
        ToolExecutionAccumulator executionResults,
        string? language,
        CancellationToken cancellationToken)
    {
        var referenceFailures = orderedCalls.Select(call => (call.Id, Outcome: RefusalBeforeRun(call, request, executionResults)))
            .Where(pair => pair.Outcome is not null).ToDictionary(pair => pair.Id, pair => pair.Outcome!, StringComparer.Ordinal);
        orderedCalls = orderedCalls.Where(call => !referenceFailures.ContainsKey(call.Id)).ToList();
        var readOnlyCalls = orderedCalls
            .Where(call => call.Name != "ask" && ai.ToolRegistry.GetTool(call.Name)?.IsReadOnly == true)
            .ToList();
        var writeCalls = orderedCalls
            .Where(call => call.Name != "ask" && ai.ToolRegistry.GetTool(call.Name)?.IsReadOnly != true)
            .ToList();
        var deferredCreations = readOnlyCalls.Count > 0 && executionResults.Policy.DefersCreationBesideRead
            ? writeCalls.Where(call => call.Name == "bulk_create_habits").ToArray() : [];
        executionResults.RequiresCreationProposal |= deferredCreations.Length > 0;
        writeCalls.RemoveAll(call => deferredCreations.Contains(call));
        await LoadMutationContextAsync(request, executionResults, writeCalls.Count > 0, cancellationToken);
        var resolvedWrites = writeCalls.ToDictionary(call => call.Id,
            call => ResolveSuggestedHabitCall(call, executionResults) is { } resolved
                ? SharedParentItems.Expand(resolved, executionResults.AllHabits, request.UserId) : null);

        var excessReads = readOnlyCalls.Skip(ChatTurnLimits.MaxReadCallsPerRound).ToArray();
        readOnlyCalls = readOnlyCalls.Take(ChatTurnLimits.MaxReadCallsPerRound).ToList();
        var earlierRevisions = await executionResults.Previews.ReadRevisionsAsync(
            readOnlyCalls, request.UserId, execution.PendingOperationStore, cancellationToken);
        var readOnlyTasks = readOnlyCalls
            .Select(call => ExecuteReadOnlyToolCallOnIsolatedScopeAsync(call, request, executionResults, cancellationToken))
            .ToList();
        var readOnlyOutcomes = await Task.WhenAll(readOnlyTasks);

        var outcomesByCallId = new Dictionary<string, ToolCallOutcome>(referenceFailures, StringComparer.Ordinal);
        foreach (var call in excessReads)
            outcomesByCallId[call.Id] = executionResults.Policy.FailedOutcome(call, "read_call_limit",
                "Read call limit reached; narrow the request or read the next page in another round.",
                new ActionResult(ToolNameToPascalCase(call.Name), ActionStatus.Failed, Error: "read_call_limit"),
                new Dictionary<string, object?> { ["limit"] = ChatTurnLimits.MaxReadCallsPerRound });
        foreach (var call in deferredCreations)
            outcomesByCallId[call.Id] = AwaitCreationReads(call, executionResults.Policy);
        for (var index = 0; index < readOnlyCalls.Count; index++)
        {
            outcomesByCallId[readOnlyCalls[index].Id] = readOnlyOutcomes[index];
            RecordSuccessfulAskRead(readOnlyCalls[index], readOnlyOutcomes[index], executionResults);
            if (readOnlyOutcomes[index].OperationResult is { Status: AgentOperationStatus.Succeeded, Payload: PendingPreviewDiscard discard })
                await DiscardPreviewAsync(readOnlyCalls[index], discard, request, executionResults, cancellationToken);
            executionResults.Policy.RecordReadSelection(readOnlyOutcomes[index], executionResults);
        }
        executionResults.Previews.KeepRevisions(earlierRevisions, outcomesByCallId);

        var selectionScope = executionResults.Policy.RejectHeldSelections(request, writeCalls, resolvedWrites, executionResults, outcomesByCallId);
        await CoalesceLogCallsAsync(writeCalls, resolvedWrites, request.UserId, executionResults, cancellationToken);
        PrepareHabitProposals(resolvedWrites, request, executionResults, language);
        await RejectInvalidRestartPlansAsync(resolvedWrites, request.UserId, executionResults,
            readOnlyOutcomes.Select(outcome => outcome.ToolResult), outcomesByCallId, cancellationToken);
        await DropLoggedLogsAsync(writeCalls, resolvedWrites, outcomesByCallId, request.UserId, executionResults, cancellationToken);
        var bulkRedirects = await JoinSameKindCallsAsync(writeCalls, resolvedWrites, outcomesByCallId, executionResults, request.UserId, cancellationToken);

        var roundPrepared = new List<PendingAgentOperation>();
        foreach (var call in writeCalls)
        {
            if (outcomesByCallId.ContainsKey(call.Id))
                continue;
            var resolved = resolvedWrites[call.Id];
            if (executionResults.Policy.HoldsUnansweredSelection(call, resolved, executionResults, selectionScope, outcomesByCallId))
                continue;
            if (bulkRedirects.TryGetValue(call.Id, out var refusal))
            {
                outcomesByCallId[call.Id] = RepeatedWriteKindOutcome(call, refusal, executionResults.Policy);
                continue;
            }
            if (resolved is not null
                && await RefuseHeldHabitDayAsync(call, resolved, roundPrepared, request, executionResults, cancellationToken) is { } dayRefusal)
            {
                outcomesByCallId[call.Id] = dayRefusal;
                continue;
            }
            if (resolved is null || !executionResults.PreviewedCalls.Add(
                Orbit.Domain.Common.AgentOperationFingerprint.Compute(resolved.Name, resolved.Args.GetRawText())))
            {
                if (resolved is not null)
                    executionResults.MergedCallIds.Add(call.Id);
                outcomesByCallId[call.Id] = ResolvedWithoutWrite(call, executionResults, language);
                continue;
            }
            var outcome = executionResults.AnsweredAtUtc is { } claim
                ? await ExecuteBlockWriteAsync(resolved, request, executionResults, claim, cancellationToken)
                : await ExecuteSingleToolCallAsync(
                    resolved, request, executionResults, execution.OperationExecutor, execution.PendingClarificationStore, cancellationToken);
            outcome = DescribeUnownedTargets(resolved, RecordHabitSetupDraft(call, outcome, executionResults), executionResults);
            if (outcome.PendingOperation is { } prepared)
                roundPrepared.Add(prepared);
            if (outcome.ToolResult.Success)
                executionResults.PreviousWriteCalls.Add(call);
            else
                executionResults.PreviewedCalls.Remove(
                    Orbit.Domain.Common.AgentOperationFingerprint.Compute(resolved.Name, resolved.Args.GetRawText()));
            outcomesByCallId[call.Id] = outcome with { ToolResult = outcome.ToolResult with { Name = call.Name } };
            await CompletePlanCallAsync(call, outcome, request, executionResults);
        }

        if (orderedCalls.FirstOrDefault(call => call.Name == "ask") is { } askCall)
            outcomesByCallId[askCall.Id] = await ExecuteAskCallAsync(askCall, request, executionResults, cancellationToken);
        LogRoundOutcomes(outcomesByCallId.Values, readOnlyCalls.Count, writeCalls.Count, excessReads.Length);
        return outcomesByCallId;
    }

    private async Task<ToolCallOutcome> ExecuteBlockWriteAsync(AiToolCall call, ProcessUserChatCommand request,
        ToolExecutionAccumulator results, DateTime claim, CancellationToken cancellationToken)
    {
        ToolCallOutcome? outcome = null;
        ActionResult[] actions = [];
        PendingAgentOperation[] pending = [];
        try
        {
            await execution.UnitOfWork.ExecuteOnceInTransactionAsync(async token =>
            {
                await AiBlockLock.AcquireAsync(execution.UnitOfWork, request.UserId, token);
                var block = await execution.BlockStore.GetAsync(request.BlockAnswer!.BlockId, request.UserId, token);
                if (block?.AnsweredAtUtc != claim || block.ResponseJson is not null)
                    throw new InvalidOperationException("Block answer reservation was lost.");
                outcome = await ExecuteSingleToolCallAsync(call, request, results, execution.OperationExecutor,
                    execution.PendingClarificationStore, token);
                if (outcome.OperationResult?.Status is AgentOperationStatus.Failed or AgentOperationStatus.Denied
                    or AgentOperationStatus.UnsupportedByPolicy)
                    throw new BlockWriteRejectedException(outcome);
                actions = results.CommittedActions.Concat(outcome.ActionResult is { Status: ActionStatus.Success } action
                    ? new[] { action } : []).ToArray();
                pending = results.CommittedPendingOperations.Concat(outcome.PendingOperation is { } operation
                    ? new[] { operation } : []).ToArray();
                if (outcome.ActionResult is { Status: ActionStatus.Success } || outcome.PendingOperation is not null)
                {
                    using (ChatTurnTimer.Measure(ChatPhase.Save))
                        await execution.UnitOfWork.SaveChangesAsync(token);
                    var user = await data.UserRepository.GetByIdAsync(request.UserId, token);
                    var line = CommittedWriteMessage(ChatLocale.Resolve(request.ClientContext, user?.Language), actions.Length > 0);
                    var recovery = new ChatResponse(line, actions, PendingOperations: pending, CorrelationId: request.CorrelationId,
                        Parts: request.ClientContext?.SupportsParts == true ? [new ChatTextPart(line)] : null);
                    if (!await execution.BlockStore.CheckpointAnswerAsync(block.Id, request.UserId, claim,
                        JsonSerializer.Serialize(recovery, ChatStreamEvent.SerializerOptions), token))
                        throw new InvalidOperationException("Block answer reservation was lost.");
                }
            }, cancellationToken);
            results.CommittedActions.Clear();
            results.CommittedActions.AddRange(actions);
            results.CommittedPendingOperations.Clear();
            results.CommittedPendingOperations.AddRange(pending);
            return outcome ?? throw new InvalidOperationException("Tool execution did not complete.");
        }
        catch (BlockWriteRejectedException exception)
        {
            return exception.Outcome;
        }
    }

    private sealed class BlockWriteRejectedException(ToolCallOutcome outcome) : Exception
    {
        public ToolCallOutcome Outcome { get; } = outcome;
    }

    private async Task LoadMutationContextAsync(ProcessUserChatCommand request, ToolExecutionAccumulator executionResults,
        bool hasWrites, CancellationToken cancellationToken)
    {
        if (hasWrites && !executionResults.HasMutationContext)
        {
            var habits = ChatTurnReadScope.For(request.UserId)?.Habits;
            if (habits is null)
                habits = await data.HabitRepository.FindAsync(habit => habit.UserId == request.UserId,
                    query => query.Include(habit => habit.Tags), cancellationToken);
            else
            {
                var tagged = await data.HabitRepository.ProjectAsync(habit => habit.UserId == request.UserId,
                    ChatHabitTags.Select, cancellationToken);
                var tagsByHabit = tagged.ToDictionary(item => item.HabitId, item => item.Tags);
                foreach (var habit in habits)
                    habit.LoadScheduleRelationsForRead(tagsByHabit.GetValueOrDefault(habit.Id) ?? [], habit.Goals);
            }
            executionResults.AllHabits = habits;
            executionResults.Habits = habits.Where(habit => !habit.IsCompleted).ToList();
            executionResults.HasMutationContext = true;
        }
    }

    private static void InvalidateTurnSnapshotIfMutated(Guid userId, IAiTool tool, AgentOperationResult result)
    {
        if (result.Status == AgentOperationStatus.Succeeded && !tool.IsReadOnly)
            ChatTurnReadScope.For(userId)?.InvalidateHabits();
    }

    /// <summary>
    /// Joins the write calls of one kind into one array call, then returns the calls that cannot join: each gets a typed error that
    /// names the array form. The guard counts the calls of earlier rounds too, so a second call of a kind never runs beside the first.
    /// </summary>
    private async Task<Dictionary<string, WriteRefusal>> JoinSameKindCallsAsync(IReadOnlyList<AiToolCall> writeCalls,
        Dictionary<string, AiToolCall?> resolvedWrites, Dictionary<string, ToolCallOutcome> outcomes, ToolExecutionAccumulator results,
        Guid userId, CancellationToken ct)
    {
        var merge = WriteArrayForms.Merge([.. writeCalls.Where(call => !outcomes.ContainsKey(call.Id))
            .Select(call => resolvedWrites[call.Id]).OfType<AiToolCall>()], name => ai.ToolRegistry.GetTool(name) is not null);
        foreach (var (id, joined) in merge.Joined)
            resolvedWrites[id] = joined;
        foreach (var id in merge.Absorbed)
        {
            resolvedWrites[id] = null;
            results.MergedCallIds.Add(id);
        }
        await DropHeldRecordsAsync(writeCalls, resolvedWrites, outcomes, merge.Refused, results, userId, ct);
        results.CappedKinds.UnionWith(merge.Refused.Values.Where(refusal => refusal.Code == WriteArrayForms.TooManyItems).Select(refusal => refusal.Target));
        var refusals = new Dictionary<string, WriteRefusal>(merge.Refused, StringComparer.Ordinal);
        var remaining = writeCalls.Where(call => !outcomes.ContainsKey(call.Id) && !refusals.ContainsKey(call.Id))
            .Select(call => resolvedWrites[call.Id]).OfType<AiToolCall>().ToArray();
        foreach (var (id, target) in BulkToolRepeatGuard.FindRedirects(remaining, results.PreviousWriteCalls, results.CappedKinds))
            refusals[id] = new WriteRefusal(WriteArrayForms.CannotJoin, target, WriteArrayForms.Of(target)!.Field);
        return refusals;
    }

    /// <summary>
    /// Takes out of each <c>bulk_log_habits</c> call the habits that are already logged on their date, as <c>BulkLogHabitsCommand</c>
    /// counts them: such a log changes nothing, so it holds no item of the preview. A call with no item left holds no preview.
    /// </summary>
    private async Task DropLoggedLogsAsync(IReadOnlyList<AiToolCall> writeCalls, Dictionary<string, AiToolCall?> resolvedWrites,
        Dictionary<string, ToolCallOutcome> outcomes, Guid userId, ToolExecutionAccumulator results, CancellationToken ct)
    {
        foreach (var call in writeCalls.Where(call => !outcomes.ContainsKey(call.Id)))
        {
            if (resolvedWrites[call.Id] is not { Name: "bulk_log_habits" } resolved
                || BulkHabitToolArguments.ParseRevisedDatedItems(resolved.Args).Items is not { } items)
                continue;
            var dates = items.Select(item => item.Date).ToHashSet();
            var ids = items.Select(item => item.HabitId).ToHashSet();
            var habits = (await data.HabitRepository.FindAsync(habit => ids.Contains(habit.Id) && habit.UserId == userId,
                query => query.Include(habit => habit.Logs.Where(log => dates.Contains(log.Date))), ct)).ToDictionary(habit => habit.Id);
            var fresh = resolved.Args.GetProperty("revised_items").EnumerateArray().Where(item =>
                !habits.TryGetValue(Guid.Parse(item.GetProperty("habit_id").GetString()!), out var habit)
                || !BulkLogHabitsCommandHandler.IsLoggedOn(habit, DateOnly.ParseExact(item.GetProperty("date").GetString()!, "yyyy-MM-dd",
                    CultureInfo.InvariantCulture))).ToArray();
            if (fresh.Length == items.Count)
                continue;
            if (fresh.Length == 0)
            {
                resolvedWrites[call.Id] = null;
                results.AlreadyLoggedCallIds.Add(call.Id);
            }
            else
                resolvedWrites[call.Id] = resolved with { Args = JsonSerializer.SerializeToElement(new { revised_items = fresh }) };
        }
    }

    /// <summary>Each of these previews that still waits in the store, with what the store holds of it.</summary>
    private async Task<IReadOnlyList<(PendingAgentOperation Pending, PendingAgentOperationExecution Stored)>> StoredPreviewsAsync(
        IEnumerable<PendingAgentOperation> previews, Guid userId, CancellationToken ct)
    {
        var stored = new List<(PendingAgentOperation, PendingAgentOperationExecution)>();
        foreach (var pending in previews.ToArray())
            if (await execution.PendingOperationStore.GetExecutionAsync(userId, pending.Id, ct) is { } found)
                stored.Add((pending, found));
        return stored;
    }

    /// <summary>
    /// Takes out of each call the records that a preview of this turn already holds with the same values, so a record that two
    /// rounds name counts one time in the one approval. A call with nothing left is answered as merged into the held preview.
    /// </summary>
    private async Task DropHeldRecordsAsync(IReadOnlyList<AiToolCall> writeCalls, Dictionary<string, AiToolCall?> resolvedWrites,
        Dictionary<string, ToolCallOutcome> outcomes, IReadOnlyDictionary<string, WriteRefusal> refused,
        ToolExecutionAccumulator results, Guid userId, CancellationToken ct)
    {
        var held = (await StoredPreviewsAsync(results.Previews.Prepared, userId, ct))
            .Select(entry => new AiToolCall(entry.Stored.OperationId, string.Empty, entry.Stored.Arguments)).ToArray();
        if (held.Length == 0)
            return;
        var today = (await execution.UserDateService.GetUserTodayAsync(userId, ct)).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        foreach (var call in writeCalls.Where(call => !outcomes.ContainsKey(call.Id) && !refused.ContainsKey(call.Id)))
        {
            if (resolvedWrites[call.Id] is not { } resolved)
                continue;
            resolvedWrites[call.Id] = WriteArrayForms.WithoutHeld(resolved, held, today);
            if (resolvedWrites[call.Id] is null)
                results.MergedCallIds.Add(call.Id);
        }
    }

    private static ToolCallOutcome RepeatedWriteKindOutcome(AiToolCall call, WriteRefusal refusal, TurnPolicy policy)
    {
        var error = refusal.Code == WriteArrayForms.TooManyItems
            ? $"One {refusal.Target} call holds at most {ChatTurnLimits.MaxItemsPerKind} records in {refusal.Field}. Send the rest in a second {refusal.Target} call."
            : $"This {call.Name} call changes a record that another call of its kind changes with other values, or it repeats a call of an earlier round. Send one {refusal.Target} call with each record one time in {refusal.Field}.";
        return policy.FailedOutcome(call, refusal.Code, error,
            new ActionResult(ToolNameToPascalCase(call.Name), ActionStatus.Failed, Error: error).WithToolResultMessage(call, key: "repeatedSingleEntity", parameters: new(ToolName: call.Name, BulkTool: refusal.Target)),
            new Dictionary<string, object?> { ["array_form"] = refusal.Target, ["field"] = refusal.Field, ["max_items"] = ChatTurnLimits.MaxItemsPerKind });
    }

    private async Task<ToolCallOutcome> ExecuteReadOnlyToolCallOnIsolatedScopeAsync(
        AiToolCall call,
        ProcessUserChatCommand request,
        ToolExecutionAccumulator executionResults,
        CancellationToken cancellationToken)
    {
        using var scope = execution.ServiceScopeFactory.CreateScope();
        var scopedExecutor = scope.ServiceProvider.GetRequiredService<IAgentOperationExecutor>();
        var scopedClarificationStore = scope.ServiceProvider.GetRequiredService<IPendingClarificationStore>();

        var outcome = await ExecuteSingleToolCallAsync(
            call, request, executionResults, scopedExecutor, scopedClarificationStore, cancellationToken);
        await CompletePlanCallAsync(call, outcome, request, executionResults);
        return outcome;
    }

    /// <summary>
    /// Executes a single tool call: resolves the tool, runs it, and produces both a result
    /// for the AI and an optional action result for the frontend.
    /// </summary>
    private static AgentExecuteOperationResponse RevisedPreviewResponse(AiToolCall call, AgentExecuteOperationResponse response) =>
        call.Name == "revise_pending_changes" && response.Operation.Payload is PendingAgentOperation revised
            ? response with { Operation = response.Operation with { Status = AgentOperationStatus.PendingConfirmation, PendingOperationId = revised.Id }, PendingOperation = revised }
            : response;

    private async Task<ToolCallOutcome> ExecuteSingleToolCallAsync(
        AiToolCall call,
        ProcessUserChatCommand request,
        ToolExecutionAccumulator executionResults,
        IAgentOperationExecutor operationExecutor,
        IPendingClarificationStore clarificationStore,
        CancellationToken cancellationToken,
        AgentExecuteOperationRequest? correctionRequest = null)
    {
        using var phase = ChatTurnTimer.Measure(ChatPhase.ToolCall);
        var tool = ai.ToolRegistry.GetTool(call.Name);
        if (tool is null)
            return UnknownToolOutcome(call);

        var capability = ai.CatalogService.GetCapabilityByChatTool(call.Name);
        if (capability is null)
            return UnsupportedByPolicyOutcome(call, tool);

        var access = tool.IsReadOnly ? "read" : "write";
        Func<Task>? onExecutionStarted = null;
        if (request.StreamSink is { } streamSink && request.ClientContext?.SupportsToolSteps == true)
        {
            onExecutionStarted = () => executionResults.EmitToolStepAsync(capability.Domain, access, streamSink);
        }

        var executionResponse = correctionRequest is null
            ? await DispatchToolCallAsync(call, request, operationExecutor, onExecutionStarted, cancellationToken)
            : await operationExecutor.ExecuteAsync(correctionRequest with { OnExecutionStarted = onExecutionStarted }, cancellationToken);
        executionResponse = RevisedPreviewResponse(call, executionResponse);
        RegisterPreviewDiscussion(call, executionResponse, executionResults);
        var operationResult = executionResults.Policy.ReadSelectionOf(call, StatusCardBuilder.ForClient(
            executionResponse.Operation with { Access = access }, request.ClientContext), request);
        var toolResult = BuildToolCallResult(call, operationResult, executionResults.Policy);
        InvalidateTurnSnapshotIfMutated(request.UserId, tool, operationResult);

        await RegisterPendingWriteAsync(request.UserId, tool, executionResponse, executionResults, cancellationToken);

        if (operationResult.Status == AgentOperationStatus.Succeeded
            && operationResult.Payload is NeedsClarificationPayload payload)
        {
            return await StashClarificationAsync(
                call, request, clarificationStore,
                new ClarificationToolResult(toolResult, operationResult, executionResponse, payload), cancellationToken);
        }

        return (operationResult.Status switch
        {
            AgentOperationStatus.PendingConfirmation => new ToolCallOutcome(
                new AiToolCallResult(call.Name, call.Id, true, null, null, null, new
                {
                    status = "awaiting_confirmation",
                    item_count = executionResponse.PendingOperation?.ChangeTargetCount,
                    habit_count = call.Name == "bulk_log_habits" ? executionResponse.PendingOperation?.Items?.Select(item => item.EntityId).Distinct().Count() : (int?)null,
                    date_count = call.Name == "bulk_log_habits" ? executionResponse.PendingOperation?.Items?.SelectMany(item => item.Fields).Where(field => field.Field == "date").Select(field => field.NewValue).Distinct().Count() : (int?)null,
                    proposed_titles = executionResponse.PendingOperation?.Items?.Select(item => item.EntityName).Distinct().Take(10).ToArray(),
                    preview_items = executionResponse.PendingOperation?.Items,
                    dates = call.Name == "bulk_log_habits" ? executionResponse.PendingOperation?.Items?
                        .SelectMany(item => item.Fields).Where(field => field.Field == "date")
                        .Select(field => field.NewValue).Distinct().Order().ToArray() : null,
                    instruction = executionResults.Policy.Instruction(executionResults.IsPreviewDiscussion
                        ? "Answer the person's question about the preview in one short sentence without figures. The preview remains pending beside the answer. Do not apply or revise anything."
                        : "The preview is the entire answer. Emit no prose before or after it. All preview facts come exclusively from preview_items.")
                }),
                null,
                null,
                executionResponse.PolicyDenial,
                executionResponse.PendingOperation,
                ChangeMeaningOf(executionResponse.PendingOperation, succeeded: false),
                AgentOperationStatus.PendingConfirmation),
            AgentOperationStatus.Denied or AgentOperationStatus.UnsupportedByPolicy => new ToolCallOutcome(
                toolResult,
                tool.IsReadOnly ? null : new ActionResult(ToolNameToPascalCase(call.Name), ActionStatus.Failed, Error: toolResult.Error).WithToolResultMessage(call),
                operationResult,
                executionResponse.PolicyDenial,
                null,
                ChangeMeaning.IsError),
            _ => new ToolCallOutcome(
                toolResult,
                BuildActionResult(call, tool, ToToolResult(operationResult)),
                operationResult,
                executionResponse.PolicyDenial,
                executionResponse.PendingOperation,
                ChangeMeaningOf(executionResponse.PendingOperation, operationResult.Status == AgentOperationStatus.Succeeded))
        }) with
        {
            PreparedResponse = executionResponse as PreparedToolOperationResponse,
            ArgumentRepairAllowed = AllowsArgumentRepair(executionResponse, request)
        };
    }

    private static void RegisterPreviewDiscussion(AiToolCall call, AgentExecuteOperationResponse response, ToolExecutionAccumulator results)
    {
        if (call.Name == "revise_pending_changes" && response.PendingOperation is not null
            && (Orbit.Application.Chat.Tools.Implementations.RevisePendingChangesTool.IsInspection(call.Args)
                || JsonArgumentParser.GetOptionalBool(call.Args, "answer_question") == true))
            results.IsPreviewDiscussion = true;
    }

    /// <summary>
    /// Keeps a later write from preparing a change that an open preview already holds. The preview ledger of the turn
    /// closes each preview that the later write covers.
    /// </summary>
    private async Task RegisterPendingWriteAsync(Guid userId, IAiTool tool,
        AgentExecuteOperationResponse response, ToolExecutionAccumulator results, CancellationToken cancellationToken)
    {
        if (response.Operation.Status != AgentOperationStatus.PendingConfirmation
            || response.PendingOperation is not { } replacement)
            return;
        if (tool.Name == "revise_pending_changes")
        {
            if (await execution.PendingOperationStore.GetExecutionAsync(userId, replacement.Id, cancellationToken) is { } stored)
                results.PendingWriteCalls[replacement.Id] = (stored.OperationId, replacement);
            return;
        }
        if (tool.IsReadOnly)
            return;
        foreach (var (id, previous) in results.PendingWriteCalls.ToArray())
        {
            if (id == replacement.Id || !IsOneKind(previous.ToolName, tool.Name)
                || !CoversPendingChanges(replacement, previous.Preview))
                continue;
            var stored = await execution.PendingOperationStore.GetExecutionAsync(userId, id, cancellationToken);
            if (stored is null)
            {
                results.SupersedePendingOperation(id);
                continue;
            }
            if (stored.PreviewFingerprint != previous.Preview.PreviewFingerprint)
                continue;
            var fingerprint = AgentOperationFingerprint.Compute(
                stored.OperationId, stored.Arguments.GetRawText());
            await results.Previews.CloseAsync(id,
                _ => execution.PendingOperationStore.CancelAsync(userId, id, fingerprint), cancellationToken);
        }
        results.PendingWriteCalls[replacement.Id] = (tool.Name, replacement);
    }

    private static bool IsOneKind(string previous, string current) =>
        BulkToolRepeatGuard.IsBulkAlternative(previous, current)
        || WriteArrayForms.KindOf(previous) == WriteArrayForms.KindOf(current);

    private static bool CoversPendingChanges(PendingAgentOperation replacement, PendingAgentOperation previous)
    {
        if (replacement.Items is not { Count: > 0 } || previous.Items is not { Count: > 0 })
            return false;
        return previous.Items.All(item =>
        {
            var fields = item.Fields.Where(field => field.Field != "habit_id").ToArray();
            return item.EntityId is { } entityId && fields.Length > 0
                && replacement.Items.Any(candidate => candidate.EntityId == entityId
                    && fields.All(field => candidate.Fields.Any(proposed => proposed.Field == field.Field
                        && SameProposedValue(field, proposed))));
        });
    }

    private static bool SameProposedValue(PendingOperationChange previous, PendingOperationChange replacement) =>
        previous.ProposedValue is { } oldValue && replacement.ProposedValue is { } newValue
            ? AgentOperationFingerprint.Canonicalize(oldValue.GetRawText())
                == AgentOperationFingerprint.Canonicalize(newValue.GetRawText())
            : replacement.NewValue == previous.NewValue;

    private ToolCallOutcome UnknownToolOutcome(AiToolCall call)
    {
        var capability = ai.CatalogService.GetCapabilityByChatTool(call.Name);
        return new ToolCallOutcome(
            new AiToolCallResult(call.Name, call.Id, false, null, null, $"Unknown tool: {call.Name}"),
            new ActionResult(ToolNameToPascalCase(call.Name), ActionStatus.Failed, Error: $"Unknown tool: {call.Name}").WithToolResultMessage(call, key: "unknownTool", parameters: new(ToolName: call.Name)),
            new AgentOperationResult(
                call.Name,
                call.Name,
                AgentRiskClass.Low,
                AgentConfirmationRequirement.None,
                AgentOperationStatus.UnsupportedByPolicy,
                PolicyReason: Orbit.Application.Common.AgentPolicyReasons.UnsupportedByPolicy,
                Access: capability is null ? null : capability.IsMutation ? "write" : "read"),
            new AgentPolicyDenial(
                call.Name,
                call.Name,
                AgentRiskClass.Low,
                AgentConfirmationRequirement.None,
                Orbit.Application.Common.AgentPolicyReasons.UnsupportedByPolicy),
            null,
            ChangeMeaning.IsError,
            FailureKey: "unknown_tool");
    }

    private static ToolCallOutcome UnsupportedByPolicyOutcome(AiToolCall call, IAiTool tool)
    {
        return new ToolCallOutcome(
            new AiToolCallResult(call.Name, call.Id, false, null, null, "Operation is unsupported by policy."),
            tool.IsReadOnly ? null : new ActionResult(ToolNameToPascalCase(call.Name), ActionStatus.Failed, Error: "Operation is unsupported by policy.").WithToolResultMessage(call),
            new AgentOperationResult(
                call.Name,
                call.Name,
                AgentRiskClass.Low,
                AgentConfirmationRequirement.None,
                AgentOperationStatus.UnsupportedByPolicy,
                Summary: BuildOperationSummary(call),
                PolicyReason: Orbit.Application.Common.AgentPolicyReasons.UnsupportedByPolicy,
                Access: tool.IsReadOnly ? "read" : "write"),
            new AgentPolicyDenial(
                call.Name,
                call.Name,
                AgentRiskClass.Low,
                AgentConfirmationRequirement.None,
                Orbit.Application.Common.AgentPolicyReasons.UnsupportedByPolicy),
            null,
            ChangeMeaning.IsError);
    }

    private static async Task<AgentExecuteOperationResponse> DispatchToolCallAsync(
        AiToolCall call,
        ProcessUserChatCommand request,
        IAgentOperationExecutor operationExecutor,
        Func<Task>? onExecutionStarted,
        CancellationToken cancellationToken)
    {
        var dispatchArgs = call.Name == "send_support_request" && !string.IsNullOrWhiteSpace(request.CorrelationId)
            ? AppendSupportTrace(call.Args, request.CorrelationId)
            : call.Args;

        return await operationExecutor.ExecuteAsync(new AgentExecuteOperationRequest(
            request.UserId,
            call.Name,
            dispatchArgs,
            AgentExecutionSurface.Chat,
            request.AuthMethod,
            request.GrantedScopes,
            request.IsReadOnlyCredential,
            request.ConfirmationToken,
            request.CorrelationId,
            IncludeChangePreview: request.ClientContext?.SupportsPendingOperationChanges == true,
            OnExecutionStarted: onExecutionStarted,
            ClientContext: request.ClientContext)
        {
            PendingOperationConversation = request.PendingOperationConversation
        }, cancellationToken);
    }


    private sealed record ClarificationToolResult(
        AiToolCallResult ToolResult,
        AgentOperationResult OperationResult,
        AgentExecuteOperationResponse ExecutionResponse,
        NeedsClarificationPayload Payload);

    private async Task<ToolCallOutcome> StashClarificationAsync(
        AiToolCall call,
        ProcessUserChatCommand request,
        IPendingClarificationStore clarificationStore,
        ClarificationToolResult toolCallResult,
        CancellationToken cancellationToken)
    {
        var (toolResult, operationResult, executionResponse, payload) = toolCallResult;
        var quickActionsJson = payload.QuickActions is null
            ? "[]"
            : JsonSerializer.Serialize(payload.QuickActions);

        var partialArgsJson = call.Args.GetRawText();
        if (partialArgsJson.Length > AppConstants.MaxClarificationArgsLength)
        {
            LogClarificationArgsTooLarge(logger, call.Name, partialArgsJson.Length);
            return new ToolCallOutcome(
                toolResult,
                new ActionResult(
                    ToolNameToPascalCase(call.Name),
                    ActionStatus.Failed,
                    Error: "Tool arguments exceeded the clarification stash limit.").WithToolResultMessage(call),
                operationResult,
                executionResponse.PolicyDenial,
                executionResponse.PendingOperation,
                ChangeMeaningOf(executionResponse.PendingOperation, succeeded: true));
        }

        var stashedId = await clarificationStore.CreateAsync(
            request.UserId,
            call.Name,
            partialArgsJson,
            payload.MissingArgumentKey,
            payload.Question,
            quickActionsJson,
            cancellationToken,
            request.ClientContext);
        LogClarificationRequested(logger, call.Name, stashedId, payload.MissingArgumentKey);
        var clarification = new ClarificationRequest(
            payload.Question,
            stashedId,
            payload.MissingArgumentKey,
            payload.QuickActions ?? Array.Empty<QuickAction>());
        return new ToolCallOutcome(
            toolResult,
            new ActionResult(
                ToolNameToPascalCase(call.Name),
                ActionStatus.NeedsClarification,
                EntityName: call.Name,
                ClarificationRequest: clarification).WithToolResultMessage(call),
            operationResult,
            executionResponse.PolicyDenial,
            executionResponse.PendingOperation,
            ChangeMeaningOf(executionResponse.PendingOperation, succeeded: true));
    }

    /// <summary>
    /// What a write call means for a change list, from what the executor gave: a preview holds a change, a success with no
    /// preview needs none, and any other result is an error.
    /// </summary>
    private static ChangeMeaning ChangeMeaningOf(PendingAgentOperation? preview, bool succeeded) =>
        preview is not null ? ChangeMeaning.HoldsPreview : succeeded ? ChangeMeaning.NeedsNoChange : ChangeMeaning.IsError;

    /// <summary>
    /// What a tool call means for a change list. Each <see cref="ToolCallOutcome"/> states one, so no reader infers it from a
    /// success flag: a call with no preview is no error when it needs no change, and an error when it does not.
    /// </summary>
    internal enum ChangeMeaning
    {
        /// <summary>The call prepared a preview that holds its change.</summary>
        HoldsPreview,

        /// <summary>The call changes nothing and needs no preview: a merged call, a repeated title or habits that are already logged.</summary>
        NeedsNoChange,

        /// <summary>The call prepared nothing that the person asked for, so the change list holds nothing.</summary>
        IsError
    }

    internal sealed record ToolCallOutcome(
        AiToolCallResult ToolResult,
        ActionResult? ActionResult,
        AgentOperationResult? OperationResult,
        AgentPolicyDenial? PolicyDenial,
        PendingAgentOperation? PendingOperation,
        ChangeMeaning Meaning,
        AgentOperationStatus? TraceStatus = null,
        PreparedToolOperationResponse? PreparedResponse = null,
        bool ArgumentRepairAllowed = false,
        string? FailureKey = null,
        ChangeError? TypedError = null);
}
