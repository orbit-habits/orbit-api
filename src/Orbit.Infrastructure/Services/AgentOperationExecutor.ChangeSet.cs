using System.Text.Json;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Tools;
using Orbit.Domain.Common;
using Orbit.Domain.Models;

namespace Orbit.Infrastructure.Services;

public partial class AgentOperationExecutor
{
    private async Task<IReadOnlyDictionary<Guid, PendingAgentOperationExecution>?> LoadChangeSetMembersAsync(
        AgentExecuteOperationRequest request, JsonElement arguments, CancellationToken ct) =>
        request.OperationId == AccountChangeSet.OperationName && AccountChangeSet.Read(arguments) is { } members
            ? await pendingOperationStore.GetExecutionsAsync(request.UserId, members.Select(member => member.PendingOperationId).ToArray(), ct)
            : null;

    private async Task<AgentConfirmationRequirement?> ChangeSetConfirmationAsync(
        JsonElement arguments, IReadOnlyDictionary<Guid, PendingAgentOperationExecution>? storedMembers,
        AgentConfirmationRequirement? required, CancellationToken ct)
    {
        if (storedMembers is null || AccountChangeSet.Read(arguments) is not { } members) return required;
        foreach (var member in members)
        {
            if (!storedMembers.TryGetValue(member.PendingOperationId, out var stored)) continue;
            var requirement = await stepUpAuthorizationBridge.GetRequiredConfirmationAsync(stored.CapabilityId, ct) ?? stored.ConfirmationRequirement;
            required = (AgentConfirmationRequirement)Math.Max((int)(required ?? AgentConfirmationRequirement.FreshConfirmation), (int)requirement);
        }
        return required;
    }

    private async Task<(IReadOnlyList<OperationExecutionContext>? Members, string? Error)> PrepareChangeSetAsync(
        OperationExecutionContext execution, CancellationToken ct)
    {
        var members = AccountChangeSet.Read(execution.Arguments);
        if (members is null) return (null, "invalid_change_set");
        var prepared = new List<OperationExecutionContext>();
        foreach (var member in members)
        {
            var result = await PrepareChangeSetMemberAsync(execution, member, ct);
            if (result.Error is not null) return (null, result.Error);
            prepared.Add(result.Member!);
        }
        return (prepared, null);
    }

    private async Task<(OperationExecutionContext? Member, string? Error)> PrepareChangeSetMemberAsync(
        OperationExecutionContext execution, AccountChangeSet.Member member, CancellationToken ct)
    {
        if (!await IsCurrentMemberAsync(execution, member, ct)) return (null, StalePreviewReason);
        var operation = catalogService.GetOperation(member.OperationId);
        var capability = operation is null ? null : catalogService.GetCapability(operation.CapabilityId);
        if (operation is not { IsMutation: true, IsAgentExecutable: true } || capability is null
            || !AiToolAtomicity.Supports(toolRegistry.GetTool(operation.Id), member.Arguments))
            return (null, Orbit.Application.Common.AgentPolicyReasons.UnsupportedByPolicy);
        var ownership = await targetOwnershipService.GetDenialReasonAsync(operation.Id, execution.Request.UserId, member.Arguments, ct);
        if (ownership is not null) return (null, ownership);
        var error = await ValidateChangeSetMemberAsync(execution.Request.UserId, member, ct, execution.Request.ClientContext);
        if (error is not null) return (null, error);
        var request = execution.Request with { OperationId = operation.Id, Arguments = member.Arguments, ConfirmationToken = null };
        var context = new OperationExecutionContext(request, operation, capability, member.Arguments,
            $"{operation.DisplayName} approved in account changes", AgentConfirmationRequirement.None);
        var access = await EvaluatePolicyAsync(context);
        return access.Status == AgentPolicyDecisionStatus.Allowed
            ? (context with { PreApprovedDecision = access }, null)
            : (null, access.Reason ?? "denied");
    }

    private async Task<bool> IsCurrentMemberAsync(OperationExecutionContext execution, AccountChangeSet.Member member, CancellationToken ct)
    {
        var stored = execution.StoredChangeSetMembers is { } loaded
            ? loaded.GetValueOrDefault(member.PendingOperationId)
            : await pendingOperationStore.GetExecutionAsync(execution.Request.UserId, member.PendingOperationId, ct);
        return stored is not null && !stored.RequiresReproposal && stored.Surface == execution.Request.Surface
            && stored.OperationId == member.OperationId
            && AgentOperationFingerprint.Compute(stored.OperationId, stored.Arguments.GetRawText())
                == (member.SourceFingerprint ?? AgentOperationFingerprint.Compute(member.OperationId, member.Arguments.GetRawText()));
    }

    private async Task<string?> ValidateChangeSetMemberAsync(Guid userId, AccountChangeSet.Member member, CancellationToken ct, AgentClientContext? clientContext)
    {
        var current = await changePreviewer.PreviewAsync(userId, member.OperationId, member.Arguments, ct, clientContext);
        if (current.IsFailure || current.Value?.PreviewFingerprint != member.PreviewFingerprint
            || current.Value.Items is not { Count: > 0 } items)
            return StalePreviewReason;
        if (ProactiveProposal.Contains(member.Arguments) && current.Value.ExecutionArguments is { } effective
            && AgentOperationFingerprint.Compute(member.OperationId, effective.GetRawText())
                != AgentOperationFingerprint.Compute(member.OperationId, member.Arguments.GetRawText()))
            return StalePreviewReason;
        var error = items.SelectMany(item => item.ValidationErrors ?? []).FirstOrDefault();
        if (error is not null) return error.ErrorCode;
        if (toolRegistry.GetTool(member.OperationId) is not IArgumentCheckTool check) return null;
        var validation = await check.CheckArgumentsAsync(member.Arguments, userId, ct);
        return validation.IsFailure ? validation.ErrorCode ?? ToolFailureCodes.InvalidArguments : null;
    }

    private async Task<ToolResult> ExecuteChangeSetAsync(OperationExecutionContext execution,
        IReadOnlyList<OperationExecutionContext> members, CancellationToken ct)
    {
        var results = new List<AgentOperationResult>();
        members = JoinMembersOfOneKind(members);
        if (members.Count > toolRegistry.GetAll().Count(tool => !tool.IsReadOnly))
            return new ToolResult(false, Error: "change_set_too_large");
        foreach (var member in members)
        {
            var result = await ExecutePolicyAndToolAsync(member, toolRegistry.GetTool(member.Operation.Id), new OperationPolicyState(), ct,
                bindsPreparedIntent: false);
            results.Add(result.Operation);
            if (result.Operation.Status != AgentOperationStatus.Succeeded || IsPartialMutation(result.Operation.Payload))
                return new ToolResult(false, Error: result.Operation.PolicyReason ?? result.Operation.ErrorCode ?? "change_set_failed", Payload: results);
        }
        var reservations = AccountChangeSet.Reservations(execution.Arguments)
            .Select(member => (member.PendingOperationId, member.Fingerprint))
            .ToArray();
        if (!await pendingOperationStore.CancelAllAsync(execution.Request.UserId, reservations))
            throw new InvalidOperationException("An approved account change lost its reservation.");
        return new ToolResult(true, Payload: results);
    }

    /// <summary>
    /// Runs at most one member for each kind that can join: the members of one array tool become one member with the records of all.
    /// A member that cannot join stays apart, so an old held change set with single calls still runs.
    /// </summary>
    internal static IReadOnlyList<OperationExecutionContext> JoinMembersOfOneKind(IReadOnlyList<OperationExecutionContext> members)
    {
        var calls = members.Select((member, index) => new AiToolCall(member.Operation.Id, index.ToString(System.Globalization.CultureInfo.InvariantCulture), member.Arguments))
            .Where(call => WriteArrayForms.Of(call.Name)?.Target == call.Name).ToArray();
        var merge = WriteArrayForms.Merge(calls);
        if (merge.Joined.Count == 0) return members;
        return [.. members.Select((member, index) => (member, id: index.ToString(System.Globalization.CultureInfo.InvariantCulture)))
            .Where(pair => !merge.Absorbed.Contains(pair.id))
            .Select(pair => merge.Joined.TryGetValue(pair.id, out var joined)
                ? pair.member with { Arguments = joined.Args, Request = pair.member.Request with { Arguments = joined.Args } }
                : pair.member)];
    }

    private static bool IsPartialMutation(object? result)
    {
        var payload = JsonSerializer.SerializeToElement(result);
        return payload.ValueKind == JsonValueKind.Object
            && payload.TryGetProperty("partial", out var partial) && partial.ValueKind == JsonValueKind.True;
    }
}
