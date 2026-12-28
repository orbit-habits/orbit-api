using System.Text.Json;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Models;
using Orbit.Application.Chat.Models;

namespace Orbit.Application.Chat.Commands;

public partial class ProcessUserChatCommandHandler
{
    private Task<IReadOnlyList<PendingAgentOperationPreview>> LoadConversationPreviewsAsync(ProcessUserChatCommand request,
        CancellationToken ct) => request.ClientContext?.ConversationId is { } id && id != Guid.Empty
            ? execution.PendingOperationStore.GetConversationPreviewsAsync(request.UserId, id, ct)
            : Task.FromResult<IReadOnlyList<PendingAgentOperationPreview>>([]);

    internal sealed class ChatTurnState
    {
        public DateTime CreatedAtUtc { get; } = DateTime.UtcNow;
        public string? UserContent { get; set; }
        public bool Enabled { get; set; }
        public bool UsedModel { get; set; }
        /// <summary>The safety service marks the new message as a possible sign that the person wants to hurt themselves.</summary>
        public bool DangerSign { get; set; }
        /// <summary>The language of the plain words of danger in the message. It picks the help line before the language of the account does.</summary>
        public CrisisLocales DangerWords { get; set; }
        public bool MessageAllowanceConsumed { get; set; }
        public List<ConversationToolCall> ToolCalls { get; } = [];
        public List<AiToolCallResult> ToolResults { get; } = [];
        public bool ExistingConversation { get; set; }
        public bool ServerEnabled { get; set; }
        public bool ConversationPrepared { get; set; }
        public Guid? ConversationId { get; set; }
        public FailedTurn? Failure { get; private set; }

        /// <summary>Marks the turn as one that gave the person no answer.</summary>
        public void MarkFailed(ProcessUserChatCommand request, string? locale, IEnumerable<string?> codes) =>
            Failure = new(request.UserId, request.Message, locale, [.. codes.OfType<string>()], request.CorrelationId);
    }

    private async Task<Result<ProcessUserChatCommand>> PrepareConversationAsync(ProcessUserChatCommand request,
        ChatTurnState recording, CancellationToken ct, IReadOnlyList<string>? enabledFlags = null)
    {
        if (recording.ConversationPrepared) return Result.Success(request);
        var enabled = enabledFlags ?? await ResolveTurnFeatureFlagsAsync(request.UserId, ct);
        recording.ConversationPrepared = true;
        if (!enabled.Contains(FeatureFlagKeys.AiConversationRecording))
            return Result.Success(request);
        if (conversationRecorder is null)
            throw new InvalidOperationException("Conversation storage is unavailable.");
        var id = request.ClientContext?.ConversationId ?? Guid.NewGuid();
        var history = await conversationRecorder.LoadHistoryAsync(request.UserId, id, ct);
        if (history is { IsFailure: true }) return history.PropagateError<ProcessUserChatCommand>();
        if (history is not { Value.Exists: true }
            && await conversationRecorder.FindLatestConversationIdAsync(request.UserId, ct) is { } latest && latest != id)
        {
            history = await conversationRecorder.LoadHistoryAsync(request.UserId, latest, ct);
            if (history is { IsFailure: true }) return history.PropagateError<ProcessUserChatCommand>();
            id = latest;
        }
        recording.ServerEnabled = true;
        recording.ConversationId = id;
        recording.ExistingConversation = history is { IsSuccess: true, Value.Exists: true };
        return Result.Success(request with
        {
            ClientContext = (request.ClientContext ?? new AgentClientContext()) with { ConversationId = id },
            History = recording.ExistingConversation ? history.Value.Messages.ToList() : request.History,
            PendingOperationConversation = new(id, recording.CreatedAtUtc, usesServerHistory: true,
                existingConversation: recording.ExistingConversation)
        });
    }

    private async Task<ChatResponse> ConversationErasedReplyAsync(ProcessUserChatCommand request,
        ChatTurnState recording, CancellationToken ct)
    {
        recording.Enabled = false;
        var user = await data.UserRepository.GetByIdAsync(request.UserId, ct);
        var isPortuguese = LocaleHelper.IsPortuguese(ChatLocale.Resolve(request.ClientContext, user?.Language));
        return ChatResponseNegotiation.ForAllowance(new ChatResponse(
            ErrorCopy.Resolve(ConversationErrors.NotFoundCode, isPortuguese), [], CorrelationId: request.CorrelationId),
            request.ClientContext, recording.MessageAllowanceConsumed);
    }

    private async Task<bool> RecordConversationAsync(ProcessUserChatCommand request,
        ChatTurnState recording, Result<ChatResponse>? response, CancellationToken ct)
    {
        if (!recording.ServerEnabled || !recording.Enabled || conversationRecorder is null) return true;
        var placement = new ConversationPlacement();
        var recorded = await conversationRecorder.RecordAsync(new ConversationTurnCapture(request.UserId, request.TurnId ?? Guid.NewGuid(),
            recording.CreatedAtUtc, recording.UserContent ?? request.Message, response is { IsSuccess: true } ? response.Value.AiMessage : null,
            JsonSerializer.Serialize(recording.ToolCalls), recording.UsedModel,
            response is { IsSuccess: true } ? JsonSerializer.Serialize(response.Value, ChatStreamEvent.SerializerOptions) : null,
            recording.ConversationId, recording.ExistingConversation, recording.ToolResults, request.ImageData, request.ImageMimeType, Placement: placement), ct);
        if (recorded && placement.ConversationId is { } placed)
            recording.ConversationId = placed;
        return recorded || !(await data.FeatureFlagService.GetEnabledKeysForUserAsync(request.UserId, ct, forceRefresh: true))
            .Contains(FeatureFlagKeys.AiConversationRecording);
    }
}
