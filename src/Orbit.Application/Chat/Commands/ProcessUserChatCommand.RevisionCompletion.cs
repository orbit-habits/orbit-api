using Orbit.Domain.Models;

namespace Orbit.Application.Chat.Commands;

public partial class ProcessUserChatCommandHandler
{
    private async Task<bool> CanCompleteRevisionRoundAsync(AiResponse response, ProcessUserChatCommand request,
        ToolExecutionAccumulator results, IReadOnlyList<AiToolCall> calls,
        IReadOnlyDictionary<string, ToolCallOutcome> outcomes, CancellationToken cancellationToken)
    {
        if (!TerminalReadDirective.IsComplete(response) || results.IsPreviewDiscussion
            || calls.Count != response.ToolCalls!.Count || outcomes.Count != calls.Count)
            return false;
        foreach (var call in calls)
            if (call.Name != "revise_pending_changes"
                || !outcomes.TryGetValue(call.Id, out var outcome)
                || !outcome.ToolResult.Success || outcome.TraceStatus != AgentOperationStatus.PendingConfirmation
                || outcome.PendingOperation is not { Items.Count: > 0 } pending
                || !await IsCurrentPendingOutcomeAsync(request.UserId, pending, results, cancellationToken))
                return false;
        return true;
    }
}
