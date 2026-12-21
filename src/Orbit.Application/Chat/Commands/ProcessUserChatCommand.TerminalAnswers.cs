using Orbit.Domain.Common;
using Orbit.Domain.Models;
using Orbit.Application.Chat.Grounding;
using Orbit.Application.Common;

namespace Orbit.Application.Chat.Commands;

public partial class ProcessUserChatCommandHandler
{
    private static bool RequiresTerminalAnswer(AiResponse response, ProcessUserChatCommand request,
        ChatContext context, ToolExecutionAccumulator results) =>
        !response.HasToolCalls && response.ConversationContext is not null
        && UsesComposition(request, context) && AskEnabled(request, context)
        && results.AskBlock is null && results.PendingSelection is null
        && results.PendingOperations.Count == 0 && results.ActionResults.Count == 0
        && !results.IsPreviewDiscussion && !CanCompleteComposition(request, context, results)
        && results.OperationResults.All(operation => operation.Status == AgentOperationStatus.Succeeded);

    /// <summary>
    /// On the <c>ai_change_plan</c> path, the turn refused a question that the person already answered
    /// (<c>repeated_decision</c>), returned a list once to check its split (<c>check_split</c>) or returned the errors of a
    /// failed list, and the model ended with no write, no preview and no question. The change is still owed, so the turn gives
    /// the model one more round, once. A complete answer (<see cref="TerminalAnswerDirective"/>) does not settle that change.
    /// </summary>
    private static bool RequiresToolFreeRound(AiResponse response, ProcessUserChatCommand request, ChatContext context,
        ToolExecutionAccumulator results, ToolFreeCorrections corrections, bool unproved) =>
        unproved || RequiresTerminalAnswer(response, request, context, results)
        || RequiresOwedChange(response, results, corrections.OwedChange);

    private static bool IsCompleteAnswer(AiResponse response, ToolExecutionAccumulator results, ToolFreeCorrections corrections,
        bool unproved, out string? answer)
    {
        answer = null;
        return !response.HasToolCalls && !unproved && !RequiresOwedChange(response, results, corrections.OwedChange)
            && TerminalAnswerDirective.TryRead(response.TextMessage, out answer);
    }

    /// <summary>The corrections that a tool-free reply got in one turn. Each runs once.</summary>
    private sealed class ToolFreeCorrections
    {
        public bool Terminal { get; set; }

        public bool OwedChange { get; set; }

        public bool ProvedAnswer { get; set; }
    }

    /// <summary>
    /// The reply holds no change, no question and no card, and its text names a record or a number that no tool returned in the
    /// turn. Grounding removes that text, so the person reads nothing. The turn gives the model one more round, once, to write
    /// the change or to read the record.
    /// </summary>
    private async Task<bool> EndsWithNoAnswerAsync(AiResponse response, ProcessUserChatCommand request, ChatContext context,
        ToolExecutionAccumulator results, ToolFreeCorrections corrections, CancellationToken ct)
    {
        if (corrections.ProvedAnswer || response.HasToolCalls || response.ConversationContext is null || !results.Policy.ChangePlan
            || request.BlockAnswer is not null || request.ConfirmationToken is not null || results.IsPreviewDiscussion
            || results.AskBlock is not null || results.PendingSelection is not null || results.PendingOperations.Count > 0
            || results.ActionResults.Count > 0 || results.Previews.Prepared.Any() || CanCompleteComposition(request, context, results))
            return false;
        var complete = TerminalAnswerDirective.TryRead(response.TextMessage, out var answer);
        if (!complete && RequiresTerminalAnswer(response, request, context, results))
            return false;
        var turn = await LoadGroundingTurnAsync(context, ct);
        return (turn.Enforce || UsesComposition(request, context))
            && CheckGrounding(complete ? answer : response.TextMessage, "Message", TurnFactSet.FromToolResults(results.ToolResults), request, turn);
    }

    private async Task<ToolRoundResult> CorrectToolFreeAnswerAsync(AiResponse response, ProcessUserChatCommand request,
        ChatContext context, ToolExecutionAccumulator results, ToolFreeCorrections corrections, int iteration,
        long budgetTokens, bool unproved, CancellationToken ct)
    {
        if (RequiresOwedChange(response, results, corrections.OwedChange))
        {
            corrections.OwedChange = true;
            return await RequireOwedChangeAsync(response, OwedChangeFeedback(results), ct);
        }
        if (unproved)
        {
            corrections.ProvedAnswer = true;
            return await RequireOwedChangeAsync(response, UnprovedAnswerFeedback, ct);
        }
        var attempted = corrections.Terminal;
        corrections.Terminal = true;
        return await CorrectTerminalAnswerAsync(response, request, context, results, attempted, iteration, budgetTokens, ct);
    }

    private static bool RequiresOwedChange(AiResponse response, ToolExecutionAccumulator results, bool attempted) =>
        !attempted && !response.HasToolCalls && response.ConversationContext is not null
        && results.Policy.ChangePlan && (results.AskRefusals.HasAnsweredRefusal || results.CheckedSplits.Count > 0 || results.ChangesNotPrepared)
        && results.AskBlock is null && results.PendingSelection is null && results.PendingOperations.Count == 0
        && results.ActionResults.Count == 0 && !results.Previews.Prepared.Any();

    private async Task<ToolRoundResult> RequireOwedChangeAsync(AiResponse response, string feedback, CancellationToken ct)
    {
        response.ConversationContext!.ResponseValidationFeedback = feedback;
        var corrected = await Model.ContinueWithToolResultsAsync(response.ConversationContext, [], null, ct);
        if (corrected.IsFailure)
            LogContinueWithToolResultsFailed(logger, corrected.Error);
        return new(corrected.IsSuccess ? corrected.Value : response);
    }

    private static string OwedChangeFeedback(ToolExecutionAccumulator results) =>
        results.AskRefusals.HasAnsweredRefusal ? AnsweredAskFeedback
        : results.FailedChangeLists > 0 || results.MissingActionReturned ? FailedListFeedback
        : CheckedSplitFeedback;

    private const string UnprovedAnswerFeedback =
        "The reply names a record or a number that no tool returned in this turn, so the person does not see it. When the person asked for a change, send the change now: the preview asks for the approval. Otherwise read the record with its tool and answer from the result.";

    private const string FailedListFeedback =
        "The change list returned errors and was not held, and the reply holds no change. Correct each error and send the whole change list now, with the change of every action that the person asked for and with the complete ID of each record. When only the person can settle a value, ask one question with ask. The person does not see these errors, and a text reply saves nothing.";

    private const string CheckedSplitFeedback =
        "The list that check_split returned was not held, and the reply holds no change. Send the whole change list now, with the change of every action that the person asked for. A text reply saves nothing.";

    private const string AnsweredAskFeedback =
        "The person already answered the question about these records, and the reply holds no change. Send the change list now for the records that the answer chose. A text reply saves nothing.";

    private async Task<ToolRoundResult> CorrectTerminalAnswerAsync(AiResponse response, ProcessUserChatCommand request,
        ChatContext context, ToolExecutionAccumulator results, bool attempted, int iteration, long budgetTokens,
        CancellationToken ct)
    {
        if (attempted || !HasAnswerCorrectionAllowance(request, context, iteration, budgetTokens))
            return InvalidTerminalAnswer(response);
        response.ConversationContext!.ResponseValidationFeedback = TerminalAnswerDirective.ValidationFeedback;
        RefreshAskSchema(response.ConversationContext, request, context, results);
        var corrected = await Model.ContinueWithToolResultsAsync(response.ConversationContext, [], null, ct);
        return corrected.IsSuccess ? new(corrected.Value)
            : new(response, ProviderError: new AppError(corrected.ErrorCode ?? ErrorMessages.AiUnavailable.Code, corrected.Error));
    }

    private static ToolRoundResult InvalidTerminalAnswer(AiResponse response) =>
        new(response, ProviderError: ErrorMessages.AiUnavailable);

    private static bool HasAnswerCorrectionAllowance(ProcessUserChatCommand request, ChatContext context,
        int iteration, long budgetTokens) => iteration < ChatTurnLimits.MaxToolIterations
        && (context.EnabledFeatureFlags.Contains(FeatureFlagKeys.AiEvalUnmetered, StringComparer.Ordinal)
            || budgetTokens < AppConstants.MaxAiRequestTotalTokens)
        && request.BlockAnswer is null && request.ConfirmationToken is null;

    private static ToolLoopResult ValidateTerminalAnswer(ToolLoopResult loop, ProcessUserChatCommand request,
        ChatContext context, ToolExecutionAccumulator results)
    {
        var response = loop.FinalResponse;
        if (!RequiresTerminalAnswer(response, request, context, results)) return loop;
        if (TerminalAnswerDirective.TryRead(response.TextMessage, out var answer))
            return loop with { FinalResponse = response with { TextMessage = answer, ConversationContext = null } };
        return response.IsTruncated
            ? loop with { FinalResponse = response with { TextMessage = null, ConversationContext = null } }
            : loop with { ProviderError = ErrorMessages.AiUnavailable };
    }
}
