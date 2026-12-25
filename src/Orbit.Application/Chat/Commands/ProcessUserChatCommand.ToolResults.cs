using System.Globalization;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Common;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat.Commands;

public partial class ProcessUserChatCommandHandler
{
    /// <summary>
    /// Builds the frontend-facing ActionResult from a tool execution result.
    /// </summary>
    private static ActionResult? BuildActionResult(AiToolCall call, ToolResult result)
    {
        if (result.ErrorCode == ErrorCodes.HabitLimitReached
            || result is { Success: true, Payload: BulkNoChangesOutcome })
            return null;

        if (!result.Success)
        {
            return new ActionResult(
                ToolNameToPascalCase(call.Name),
                ActionStatus.Failed,
                EntityName: result.EntityName,
                Error: result.Error).WithToolResultMessage(call, result.Payload);
        }

        return new ActionResult(
            ToolNameToPascalCase(call.Name),
            ActionStatus.Success,
            result.EntityId is not null ? Guid.Parse(result.EntityId) : null,
            result.EntityName).WithToolResultMessage(call, result.Payload);
    }

    private static string? BuildToolError(AgentOperationResult operationResult)
    {
        return operationResult.Status switch
        {
            AgentOperationStatus.Denied => $"Policy denied: {operationResult.PolicyReason}",
            AgentOperationStatus.UnsupportedByPolicy => "Operation is unsupported by policy.",
            AgentOperationStatus.PendingConfirmation => "Confirmation required before this action can run.",
            AgentOperationStatus.Failed => string.Equals(operationResult.PolicyReason, ToolFailureCodes.UnexpectedError, StringComparison.Ordinal)
                ? "An unexpected error occurred."
                : operationResult.PolicyReason,
            _ => null
        };
    }

    private static ToolResult ToToolResult(AgentOperationResult operationResult)
    {
        return new ToolResult(
            operationResult.Status == AgentOperationStatus.Succeeded,
            operationResult.TargetId,
            operationResult.TargetName,
            BuildToolError(operationResult),
            operationResult.Payload, operationResult.ErrorCode);
    }

    /// <summary>
    /// Converts snake_case tool names to PascalCase for backward compatibility with the frontend.
    /// e.g., "log_habit" -> "LogHabit", "create_sub_habit" -> "CreateSubHabit"
    /// </summary>
    private static string ToolNameToPascalCase(string toolName)
    {
        var parts = toolName.Split('_');
        return string.Concat(parts.Select(p =>
            string.IsNullOrEmpty(p) ? p : char.ToUpper(p[0], CultureInfo.InvariantCulture) + p[1..]));
    }
}
