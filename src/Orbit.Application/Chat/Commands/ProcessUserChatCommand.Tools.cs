using Microsoft.Extensions.DependencyInjection;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat.Commands;

public partial class ProcessUserChatCommandHandler
{
    private static async Task<AgentExecuteOperationResponse> DispatchToolCallAsync(
        AiToolCall call,
        ProcessUserChatCommand request,
        IAgentOperationExecutor operationExecutor,
        Func<Task>? onExecutionStarted,
        CancellationToken cancellationToken)
    {
        return await operationExecutor.ExecuteAsync(new AgentExecuteOperationRequest(
            request.UserId,
            call.Name,
            call.Args,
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
}
