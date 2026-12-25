using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Tests.Shared;

/// <summary>Short forms for a test that arranges or reads the stored previews. The product code uses only the async methods.</summary>
public static class PendingOperationStoreCalls
{
    public static PendingAgentOperation Create(this IPendingAgentOperationStore store, Guid userId, AgentCapability capability,
        string operationId, string argumentsJson, string summary, string operationFingerprint, AgentExecutionSurface surface,
        PendingOperationConversation? conversation = null) =>
        Wait(store.CreateAsync(userId, capability, operationId, argumentsJson, summary, operationFingerprint, surface, conversation));

    public static PendingAgentOperationConfirmation? Confirm(this IPendingAgentOperationStore store, Guid userId, Guid pendingOperationId) =>
        Wait(store.ConfirmAsync(userId, pendingOperationId));

    public static PendingAgentOperationExecution? GetExecution(this IPendingAgentOperationStore store, Guid userId, Guid pendingOperationId) =>
        Wait(store.GetExecutionAsync(userId, pendingOperationId));

    public static bool IsAwaitingConfirmation(this IPendingAgentOperationStore store, Guid userId, Guid pendingOperationId) =>
        Wait(store.IsAwaitingConfirmationAsync(userId, pendingOperationId));

    public static IReadOnlyList<PendingHabitCreation> GetPendingHabitCreations(this IPendingAgentOperationStore store, Guid userId) =>
        Wait(store.GetPendingHabitCreationsAsync(userId));

    public static IReadOnlyList<PendingAgentOperationExecution> GetAwaiting(this IPendingAgentOperationStore store, Guid userId) =>
        Wait(store.GetAwaitingAsync(userId));

    public static IReadOnlyList<Guid>? FindHabitCreationReplacement(
        this IPendingAgentOperationStore store, Guid userId, string title, Guid? parentHabitId) =>
        Wait(store.FindHabitCreationReplacementAsync(userId, title, parentHabitId));

    public static bool Revise(this IPendingAgentOperationStore store, Guid userId, Guid pendingOperationId, string expectedFingerprint,
        string argumentsJson, string operationFingerprint, string previewFingerprint, PendingOperationChangePreview? revisedPreview = null) =>
        Wait(store.ReviseAsync(userId, pendingOperationId, expectedFingerprint, argumentsJson, operationFingerprint, previewFingerprint, revisedPreview));

    public static PendingAgentOperationRevision? GetRevision(this IPendingAgentOperationStore store, Guid userId, Guid pendingOperationId) =>
        Wait(store.GetRevisionAsync(userId, pendingOperationId));

    public static bool Restore(this IPendingAgentOperationStore store, Guid userId, Guid pendingOperationId, string expectedFingerprint,
        PendingAgentOperationRevision revision) =>
        Wait(store.RestoreAsync(userId, pendingOperationId, expectedFingerprint, revision));

    public static bool Cancel(this IPendingAgentOperationStore store, Guid userId, Guid pendingOperationId, string expectedFingerprint) =>
        Wait(store.CancelAsync(userId, pendingOperationId, expectedFingerprint));

    public static bool CancelAll(this IPendingAgentOperationStore store, Guid userId,
        IReadOnlyList<(Guid PendingOperationId, string ExpectedFingerprint)> operations) =>
        Wait(store.CancelAllAsync(userId, operations));

    public static bool Withdraw(this IPendingAgentOperationStore store, Guid userId, Guid pendingOperationId, string expectedFingerprint,
        IReadOnlyCollection<Guid>? releasedMemberIds = null) =>
        Wait(store.WithdrawAsync(userId, pendingOperationId, expectedFingerprint, releasedMemberIds));

    public static bool TryConsumeFreshConfirmation(this IPendingAgentOperationStore store, Guid userId, string capabilityId,
        string operationFingerprint, string confirmationToken, bool requireStepUp) =>
        Wait(store.TryConsumeFreshConfirmationAsync(userId, capabilityId, operationFingerprint, confirmationToken, requireStepUp));

    public static PendingAgentOperationExecution? GetConfirmedExecution(this IPendingAgentOperationStore store, Guid userId, string capabilityId,
        string operationFingerprint, string confirmationToken) =>
        Wait(store.GetConfirmedExecutionAsync(userId, capabilityId, operationFingerprint, confirmationToken));

    public static bool RecordExecution(this IPendingAgentOperationStore store, Guid userId, Guid pendingOperationId, AgentOperationResult operation) =>
        Wait(store.RecordExecutionAsync(userId, pendingOperationId, operation));

    private static T Wait<T>(Task<T> task) => task.GetAwaiter().GetResult();
}
