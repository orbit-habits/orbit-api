using Orbit.Domain.Common;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat;

public interface IConversationTurnRecorder
{
    Task<bool> RecordAsync(ConversationTurnCapture turn, CancellationToken cancellationToken = default);
    Task<Result<StoredConversationHistory>> LoadHistoryAsync(Guid userId, Guid conversationId, CancellationToken cancellationToken = default);
    /// <summary>The conversation of the newest turn of the account, or null when the account has no conversation.</summary>
    Task<Guid?> FindLatestConversationIdAsync(Guid userId, CancellationToken cancellationToken = default);
    Task<ConversationPage?> GetLatestAsync(Guid userId, Guid? conversationId, long? beforeOrder, int pageSize, CancellationToken cancellationToken = default);
    Task<StoredConversationImage?> ReadImageAsync(Guid userId, Guid conversationId, Guid turnId, CancellationToken cancellationToken = default);
    Task<bool> DeleteAsync(Guid userId, Guid conversationId, CancellationToken cancellationToken = default);

    /// <summary>Deletes the account's conversations in one transaction and returns the ids that existed.</summary>
    Task<IReadOnlyList<Guid>> DeleteManyAsync(Guid userId, IReadOnlyList<Guid> conversationIds, CancellationToken cancellationToken = default);
}

public sealed record StoredConversationHistory(bool Exists, IReadOnlyList<ChatHistoryMessage> Messages);

public sealed record ConversationPage(Guid ConversationId, IReadOnlyList<ConversationDisplayTurn> Turns, long? BeforeOrder);

public sealed record ConversationDisplayTurn(Guid TurnId, long Order, string Role, DateTime CreatedAtUtc,
    string? Content, string? ResponseJson, string PreviewOutcomesJson, ConversationImageReference? Image,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] AiPlan? Plan = null);

public sealed record ConversationImageReference(string FileName, string ContentType, string Sha256, string? Url = null);
public sealed record StoredConversationImage(Stream Data, string ContentType);

public sealed record ConversationTurnCapture(
    Guid UserId,
    Guid TurnId,
    DateTime CreatedAtUtc,
    string UserContent,
    string? AssistantContent,
    string ToolCallsJson,
    bool UsedModel,
    string? ResponseJson = null,
    Guid? ConversationId = null,
    bool ExistingConversation = false,
    IReadOnlyList<AiToolCallResult>? ToolResults = null,
    byte[]? ImageData = null,
    string? ImageMimeType = null,
    IReadOnlyList<string>? EnabledFeatureFlags = null,
    ConversationPlacement? Placement = null);

/// <summary>The recorder writes here the conversation that holds the turn, which differs from the asked id after a join.</summary>
public sealed class ConversationPlacement
{
    public Guid? ConversationId { get; set; }
}
