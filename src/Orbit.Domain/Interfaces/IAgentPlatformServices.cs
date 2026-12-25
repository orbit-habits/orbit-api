using System.Text.Json;
using Orbit.Domain.Common;
using Orbit.Domain.Models;

namespace Orbit.Domain.Interfaces;

public interface IAppSurfaceCatalog
{
    IReadOnlyList<AppSurface> GetSurfaces();
}

public interface IAgentCatalogService
{
    IReadOnlyList<AgentCapability> GetCapabilities();
    IReadOnlyList<AgentOperation> GetOperations();
    IReadOnlyList<AppSurface> GetSurfaces();
    IReadOnlyList<UserDataCatalogEntry> GetUserDataCatalog();
    AgentCapability? GetCapability(string capabilityId);
    AgentOperation? GetOperation(string operationId);
    AgentCapability? GetCapabilityByChatTool(string toolName);
    AgentCapability? GetCapabilityByMcpTool(string toolName);
}

public interface IAgentPolicyEvaluator
{
    Task<AgentPolicyDecision> EvaluateAsync(AgentPolicyEvaluationContext context);
}

/// <summary>
/// Keeps each change that waits for the approval of the person. A read stops with its request. A write takes no
/// cancellation token: it always finishes, so a dropped connection never leaves half of an approval behind.
/// </summary>
public interface IPendingAgentOperationStore
{
    Task<PendingAgentOperation> CreateAsync(
        Guid userId,
        AgentCapability capability,
        string operationId,
        string argumentsJson,
        string summary,
        string operationFingerprint,
        AgentExecutionSurface surface,
        PendingOperationConversation? conversation = null);

    /// <summary>The changes that the person saw in this conversation, from the oldest to the newest, each with its outcome.</summary>
    Task<IReadOnlyList<PendingAgentOperationPreview>> GetConversationPreviewsAsync(
        Guid userId, Guid conversationId, CancellationToken cancellationToken = default);

    Task<PendingAgentOperationConfirmation?> ConfirmAsync(Guid userId, Guid pendingOperationId);
    Task<PendingAgentOperationExecution?> GetExecutionAsync(Guid userId, Guid pendingOperationId, CancellationToken cancellationToken = default);
    Task<bool> IsAwaitingConfirmationAsync(Guid userId, Guid pendingOperationId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PendingAgentOperationExecution>> GetAwaitingAsync(Guid userId, CancellationToken cancellationToken = default);
    /// <summary>
    /// The operations that did not run, were not cancelled and did not expire: each one that awaits approval and each
    /// one that the person approved.
    /// </summary>
    Task<IReadOnlyList<Guid>> GetOpenIdsAsync(Guid userId, CancellationToken cancellationToken = default);
    /// <summary>
    /// Binds new arguments and a new preview fingerprint. Pass <paramref name="revisedPreview"/> only for a revision or
    /// a refresh that the person asked for: it keeps the preview that the person approves and marks the preview revised.
    /// A server preview binding passes no preview.
    /// </summary>
    Task<bool> ReviseAsync(Guid userId, Guid pendingOperationId, string expectedFingerprint,
        string argumentsJson, string operationFingerprint, string previewFingerprint,
        PendingOperationChangePreview? revisedPreview = null);
    Task<bool> CancelAsync(Guid userId, Guid pendingOperationId, string expectedFingerprint);
    Task<IReadOnlyDictionary<Guid, PendingAgentOperationExecution>> GetExecutionsAsync(
        Guid userId, IReadOnlyCollection<Guid> pendingOperationIds, CancellationToken cancellationToken = default);
    Task<bool> CancelAllAsync(Guid userId, IReadOnlyList<(Guid PendingOperationId, string ExpectedFingerprint)> operations);
    /// <summary>
    /// Cancels a preview that its own chat turn withdrew before the person saw it, and detaches it from its
    /// conversation, so <see cref="GetConversationPreviewsAsync"/> never lists it. A change set withdraws each member
    /// that it still reserves the same way, except each one in <paramref name="releasedMemberIds"/>, which stays open.
    /// </summary>
    Task<bool> WithdrawAsync(Guid userId, Guid pendingOperationId, string expectedFingerprint,
        IReadOnlyCollection<Guid>? releasedMemberIds = null);
    Task<PendingAgentOperationExecution?> GetConfirmedExecutionAsync(Guid userId, string capabilityId,
        string operationFingerprint, string confirmationToken, CancellationToken cancellationToken = default);
    Task<bool> TryConsumeFreshConfirmationAsync(
        Guid userId,
        string capabilityId,
        string operationFingerprint,
        string confirmationToken,
        bool requireStepUp);
    Task<bool> RecordExecutionAsync(Guid userId, Guid pendingOperationId, AgentOperationResult operation);
}

public interface IPendingClarificationStore
{
    Task<PendingClarificationData?> GetForResolutionAsync(
        Guid operationId,
        Guid userId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically claims the clarification as resolved. Returns true iff this caller
    /// is the one that flipped <c>ResolvedAtUtc</c> from null to a value, and closes the
    /// TOCTOU window between get-and-resolve. Concurrent callers see false and must
    /// short-circuit (e.g., 409 Conflict) without re-invoking the tool.
    /// </summary>
    Task<bool> MarkResolvedAsync(
        Guid operationId,
        Guid userId,
        CancellationToken cancellationToken = default);
}

public interface IAgentStepUpService
{
    Task<Result<AgentStepUpChallenge>> IssueChallengeAsync(
        Guid userId,
        Guid pendingOperationId,
        string language,
        CancellationToken cancellationToken = default);

    Task<Result<PendingAgentOperation>> VerifyChallengeAsync(
        Guid userId,
        Guid pendingOperationId,
        Guid challengeId,
        string code,
        CancellationToken cancellationToken = default);
}

public interface IAgentStepUpAuthorizationBridge
{
    Task<AgentConfirmationRequirement?> GetRequiredConfirmationAsync(
        string capabilityId,
        CancellationToken cancellationToken = default);

    Task OnStepUpVerifiedAsync(string capabilityId, Guid userId);
}

public interface IAgentAuditService
{
    Task RecordAsync(AgentAuditEntry entry, CancellationToken cancellationToken = default);
}

public interface IAgentTargetOwnershipService
{
    Task<string?> GetDenialReasonAsync(
        string operationId,
        Guid userId,
        JsonElement arguments,
        CancellationToken cancellationToken = default);
}

public interface IAgentOperationExecutor
{
    Task<AgentExecuteOperationResponse> ExecuteAsync(
        AgentExecuteOperationRequest request,
        CancellationToken cancellationToken = default);
}

public interface IPendingOperationChangePreviewer
{
    Task<Result<PendingOperationChangePreview?>> PreviewAsync(
        Guid userId,
        string operationId,
        JsonElement arguments,
        CancellationToken cancellationToken = default,
        AgentClientContext? clientContext = null);
}

public interface IDestructiveOperationPreviewer
{
    Task<PendingOperationChangePreview?> PreviewAsync(Guid userId, string operationId,
        JsonElement arguments, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reports whether this previewer owns <paramref name="operationId"/>. An operation it does
    /// not own falls back to the preview built from the arguments of the held write.
    /// </summary>
    bool Handles(string operationId);
}

public interface IDistributedRateLimitService
{
    Task<DistributedRateLimitDecision> TryAcquireAsync(
        string policyName,
        string partitionKey,
        CancellationToken cancellationToken = default);

    Task<DistributedRateLimitDecision> TryAcquireLeaseAsync(
        string policyName,
        string partitionKey,
        int permitLimit,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default);

    Task<(DistributedRateLimitDecision RateLimit, DistributedRateLimitDecision? Lease)> TryAcquireWithLeaseAsync(
        string policyName, string partitionKey, string leasePolicy, int permitLimit, TimeSpan leaseDuration,
        CancellationToken cancellationToken = default);

    Task ReleaseLeaseAsync(
        string policyName,
        string partitionKey,
        DateTime leaseEndsAtUtc,
        CancellationToken cancellationToken = default);
}

public interface IFeatureFlagService
{
    Task<IReadOnlyList<ResolvedFeatureFlag>> ResolveForUserAsync(Guid userId, CancellationToken cancellationToken = default);
    Task<IReadOnlyDictionary<Guid, IReadOnlyList<string>>> GetEnabledKeysForUsersAsync(
        IReadOnlyCollection<Orbit.Domain.Entities.User> users, CancellationToken cancellationToken = default);
    void Invalidate();

    Task<IReadOnlyList<string>> GetEnabledKeysForUserAsync(
        Guid userId,
        CancellationToken cancellationToken = default,
        bool forceRefresh = false);
}

public sealed record ResolvedFeatureFlag(string Key, bool Enabled, string? PlanRequirement);
