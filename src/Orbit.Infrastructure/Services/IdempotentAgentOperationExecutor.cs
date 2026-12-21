using MediatR;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Tools;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Infrastructure.Services;

public sealed class IdempotentAgentOperationExecutor(ISender sender, AgentOperationExecutor executor, IAgentCatalogService catalog,
    AiToolRegistry toolRegistry) : IAgentOperationExecutor
{
    public Task<AgentExecuteOperationResponse> ExecuteAsync(AgentExecuteOperationRequest request, CancellationToken cancellationToken = default) =>
        request.Surface == AgentExecutionSurface.Mcp && catalog.GetOperation(request.OperationId)?.IsMutation == true
            ? sender.Send(new ExecuteAgentMutationCommand(request, CallsProvider(request)), cancellationToken)
            : executor.ExecuteAsync(request, cancellationToken);

    /// <summary>
    /// True when the call leaves the database: a provider-call shape, or a tool or shape that never joins the executor's
    /// unit of work (an external-effect tool such as a payment, an account, a key or a calendar provider). The replay
    /// transaction would hold its connection and row locks for the whole outside call, and a rollback could not undo
    /// the outside effect.
    /// </summary>
    private bool CallsProvider(AgentExecuteOperationRequest request)
    {
        var tool = toolRegistry.GetTool(request.OperationId);
        return tool is not null
            && (tool is IProviderCallTool provider && provider.CallsProvider(request.Arguments)
                || !AiToolAtomicity.Supports(tool, request.Arguments));
    }
}
