using System.Security.Cryptography;
using System.Text.Json;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Models;
using Orbit.Application.Chat.Validators;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Services;

public sealed partial class ConversationTurnRecorder(
    OrbitDbContext db,
    IUnitOfWork work,
    IFeatureFlagService flags,
    IEncryptionService encryption,
    IObjectStorageService storage,
    IOptions<AiSettings> aiSettings,
    ILogger<ConversationTurnRecorder> logger) : IConversationTurnRecorder
{
    public const int HistoryRows = 10;
    public const int ImageHistoryRows = 6;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public async Task<bool> RecordAsync(ConversationTurnCapture turn, CancellationToken cancellationToken = default)
    {
        if (!(await flags.GetEnabledKeysForUserAsync(turn.UserId, cancellationToken, forceRefresh: true)).Contains(FeatureFlagKeys.AiConversationRecording))
            return false;
        await new ConversationTurnCaptureValidator().ValidateAndThrowAsync(turn, cancellationToken);
        var conversationId = turn.ConversationId ?? turn.TurnId;
        if (await db.ConversationTurns.AsNoTracking().AnyAsync(row => row.UserId == turn.UserId
            && row.ConversationId == conversationId && row.TurnId == turn.TurnId, cancellationToken))
            return true;
        var (imageKey, imageSha256) = ImageMetadata(turn, conversationId);
        var uploaded = false;
        var recorded = false;
        try
        {
            if (imageKey is not null)
            {
                await storage.PutPrivateAsync(imageKey, turn.ImageMimeType!, turn.ImageData!, cancellationToken);
                uploaded = true;
            }
            recorded = await RecordRowsAsync(turn, conversationId, imageKey, imageSha256, cancellationToken);
            return recorded;
        }
        finally
        {
            if (uploaded && !recorded)
                await storage.DeletePrivateAsync(imageKey!, CancellationToken.None);
        }
    }

    private Task<bool> RecordRowsAsync(ConversationTurnCapture turn, Guid conversationId, string? imageKey, string? imageSha256,
        CancellationToken cancellationToken)
    {
        return work.ExecuteInTransactionAsync(async token =>
        {
            await work.AcquireUserRowLockAsync(turn.UserId, token);
            if (!(await flags.GetEnabledKeysForUserAsync(turn.UserId, token, forceRefresh: true)).Contains(FeatureFlagKeys.AiConversationRecording))
                return false;
            await new ConversationTurnCaptureValidator().ValidateAndThrowAsync(turn, token);
            if (!encryption.IsConfigured || !db.HasEncryptionService)
                throw new InvalidOperationException("Conversation storage requires configured field encryption.");
            var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(user => user.Id == turn.UserId, token);
            if (!CanRecord(user, turn.CreatedAtUtc))
                return false;
            var query = db.ConversationTurns.Where(row => row.UserId == turn.UserId && row.ConversationId == conversationId);
            if (turn.ExistingConversation && !await query.AnyAsync(token))
                return false;
            if (await db.ConversationTurns.AnyAsync(row => row.ConversationId == conversationId && row.UserId != turn.UserId, token))
                throw new InvalidOperationException("Conversation is unavailable.");
            if (await query.AnyAsync(row => row.TurnId == turn.TurnId, token))
                return true;
            var order = (await query.MaxAsync(row => row.TurnOrder, token) ?? 0) + 1;
            var summaries = SerializeToolResults(turn.ToolResults);
            var previews = await db.PendingAgentOperations.AsNoTracking().Where(item => item.UserId == turn.UserId
                && item.ConversationId == conversationId && item.CreatedAtUtc == turn.CreatedAtUtc
                && item.PreviewFingerprint != null).OrderBy(item => item.Id).ToListAsync(token);
            var outcomes = JsonSerializer.Serialize(previews.Select(Preview));
            var responseJson = turn.ResponseJson;
            var plan = AiPlan.Read(responseJson);
            foreach (var preview in previews.Select(Preview))
                plan = plan?.PreviewOutcome(preview.PendingOperationId, preview.Outcome);
            responseJson = AiPlan.Write(responseJson, plan);
            var userRow = ConversationTurn.Create(turn.UserId, turn.TurnId, "user", turn.CreatedAtUtc, null,
                turn.UserContent, "[]", conversationId: conversationId, turnOrder: order,
                imageObjectKey: imageKey, imageContentType: imageKey is null ? null : turn.ImageMimeType, imageSha256: imageSha256);
            var assistantRow = ConversationTurn.Create(turn.UserId, turn.TurnId, "assistant", turn.CreatedAtUtc,
                turn.UsedModel ? aiSettings.Value.Model : null, turn.AssistantContent, turn.ToolCallsJson, responseJson,
                conversationId, order + 1, summaries, outcomes,
                modelContextJson: BuildModelContext(turn.AssistantContent, responseJson, summaries, outcomes));
            if (userRow.IsFailure || assistantRow.IsFailure)
                throw new InvalidOperationException(userRow.IsFailure ? userRow.Error : assistantRow.Error);
            db.ConversationTurns.AddRange(userRow.Value, assistantRow.Value);
            await work.SaveChangesAsync(token);
            return true;
        }, cancellationToken);
    }

    private static string SerializeToolResults(IReadOnlyList<AiToolCallResult>? results)
    {
        var json = JsonSerializer.Serialize(results ?? [], JsonOptions);
        return json.Length <= 12_000 ? json : "[" + ModelToolPayload.Fit(json, 12_000).ToJsonString() + "]";
    }

    private static bool CanRecord(User? user, DateTime startedAtUtc) =>
        user is { IsDeactivated: false } && !(user.ConversationHistoryClearedAtUtc >= startedAtUtc);

    private static (string? Key, string? Sha256) ImageMetadata(ConversationTurnCapture turn, Guid conversationId)
    {
        if (turn.ImageData is not { Length: > 0 }) return (null, null);
        var extension = turn.ImageMimeType switch
        {
            "image/png" => "png",
            "image/jpeg" => "jpg",
            "image/webp" => "webp",
            _ => throw new ArgumentException("Conversation image type is invalid.")
        };
        return ($"{turn.UserId}/conversations/{conversationId}/{turn.TurnId}-{Guid.NewGuid():N}.{extension}",
            Convert.ToHexStringLower(SHA256.HashData(turn.ImageData)));
    }

    internal static ConversationPreviewOutcome Preview(PendingAgentOperationState state)
    {
        var outcome = state.ConsumedAtUtc.HasValue ? state.ConfirmationTokenHash is null ? "rejected" : "approved"
            : state.ConfirmedAtUtc.HasValue ? "approved"
            : state.IsExpired(TimeProvider.System.GetUtcNow().UtcDateTime) ? "expired"
            : state.RevisionNumber > 1 ? "edited" : "pending";
        var approved = outcome == "approved";
        var execution = approved && state.ExecutionJson is { } json ? JsonSerializer.Deserialize<JsonElement>(json) : (JsonElement?)null;
        var revisedPreview = approved && state.RevisedPreviewJson is { } preview ? JsonSerializer.Deserialize<JsonElement>(preview) : (JsonElement?)null;
        return new(state.Id, outcome, JsonSerializer.SerializeToElement(ModelToolPayload.Fit(state.ArgumentsJson, 8_000)), state.RevisionNumber,
            execution, revisedPreview, approved ? state.PreviewRevised : null);
    }

    public async Task<Result<StoredConversationHistory>> LoadHistoryAsync(Guid userId, Guid conversationId,
        CancellationToken cancellationToken = default)
    {
        if (await db.ConversationTurns.AsNoTracking().AnyAsync(row => row.ConversationId == conversationId && row.UserId != userId, cancellationToken))
            return Result.Failure<StoredConversationHistory>(ConversationErrors.NotFound);
        var rows = await db.ConversationTurns.AsNoTracking().Where(row => row.UserId == userId && row.ConversationId == conversationId)
            .OrderByDescending(row => row.TurnOrder).Take(HistoryRows).ToListAsync(cancellationToken);
        await ReconcilePlansAsync(userId, rows, cancellationToken);
        rows.Reverse();
        var image = rows.TakeLast(ImageHistoryRows).LastOrDefault(row => row.ImageObjectKey is not null);
        var messages = new List<ChatHistoryMessage>();
        foreach (var row in rows)
        {
            if (row.Role == "assistant")
            {
                messages.Add(AssistantHistory(row.Content, row.ResponseJson,
                    row.ModelContextJson ?? BuildModelContext(row.Content, row.ResponseJson, row.ToolResultsJson, row.PreviewOutcomesJson)));
                continue;
            }
            byte[]? bytes = null;
            if (ReferenceEquals(row, image))
            {
                await using var source = await storage.ReadPrivateAsync(row.ImageObjectKey!, cancellationToken);
                await using var verified = new VerifiedConversationImageStream(source, row.ImageSha256!);
                using var buffer = new MemoryStream();
                await verified.CopyToAsync(buffer, cancellationToken);
                bytes = buffer.ToArray();
            }
            messages.Add(new(row.Role, row.Content ?? string.Empty) { ServerOwned = true, ImageData = bytes, ImageMimeType = row.ImageContentType });
        }
        return Result.Success(new StoredConversationHistory(rows.Count > 0, messages));
    }

    internal static ChatHistoryMessage AssistantHistory(string? content, string? responseJson, string modelContextJson) =>
        new(ChatHistoryMessage.AssistantRole, content ?? string.Empty)
        { ServerOwned = true, ModelContext = new(modelContextJson), Ask = ReadAsk(responseJson) };

    private static RecordedAsk? ReadAsk(string? responseJson)
    {
        if (string.IsNullOrWhiteSpace(responseJson)) return null;
        try
        {
            if (JsonSerializer.Deserialize<ChatResponse>(responseJson, ChatStreamEvent.SerializerOptions)?.Parts is not { Count: > 0 } parts)
                return null;
            List<string> texts = [], optionIds = [];
            foreach (var part in parts.OfType<ChatBlockPart>())
            {
                if (part.Block is not JsonElement payload) continue;
                if (part.Kind == AiBlockKinds.Choice && payload.Deserialize<AiChoiceBlock>(ChatStreamEvent.SerializerOptions) is { } choice)
                {
                    if (!string.IsNullOrEmpty(choice.Question)) texts.Add(choice.Question);
                    AddOptions(choice.Options?.Select(option => (option.Id, option.Label)), texts, optionIds);
                }
                else if (part.Kind == AiBlockKinds.Question && payload.Deserialize<AiQuestionBlock>(ChatStreamEvent.SerializerOptions) is { } question)
                    foreach (var item in question.Questions ?? [])
                    {
                        if (item.Prompt is not null) texts.Add(item.Prompt);
                        AddOptions(item.Options?.Select(option => (option.Id, option.Label)), texts, optionIds);
                    }
            }
            return texts.Count == 0 && optionIds.Count == 0 ? null : new(texts, optionIds);
        }
        catch (JsonException) { return null; }
    }

    private static void AddOptions(IEnumerable<(string Id, string Label)>? options, List<string> texts, List<string> ids)
    {
        foreach (var (id, label) in options ?? [])
        {
            if (label is not null) texts.Add(label);
            if (id is not null) ids.Add(id);
        }
    }

    internal static string BuildModelContext(string? content, string? response, string results, string previews)
    {
        var context = JsonSerializer.Serialize(new
        {
            assistant_text = content,
            assistant_parts = response is null ? null : ModelToolPayload.Fit(response, 4_000),
            tool_results = JsonSerializer.Deserialize<JsonElement>(results),
            preview_outcomes = JsonSerializer.SerializeToElement((JsonSerializer.Deserialize<ConversationPreviewOutcome[]>(previews) ?? [])
                .Select(preview => preview with { Execution = null, RevisedPreview = null, PreviewRevised = null }))
        }, JsonOptions);
        return ModelToolPayload.Fit(context, 12_000).ToJsonString();
    }

    public async Task<ConversationPage?> GetLatestAsync(Guid userId, Guid? conversationId, long? beforeOrder, int pageSize,
        CancellationToken cancellationToken = default)
    {
        conversationId ??= await db.ConversationTurns.AsNoTracking().Where(row => row.UserId == userId && row.ConversationId != null)
            .OrderByDescending(row => row.CreatedAtUtc).ThenByDescending(row => row.Id)
            .Select(row => row.ConversationId).FirstOrDefaultAsync(cancellationToken);
        if (conversationId is null) return null;
        var rows = await db.ConversationTurns.AsNoTracking().Where(row => row.UserId == userId && row.ConversationId == conversationId
            && (!beforeOrder.HasValue || row.TurnOrder < beforeOrder))
            .OrderByDescending(row => row.TurnOrder).Take(pageSize + 1).ToListAsync(cancellationToken);
        if (rows.Count == 0) return null;
        await ReconcilePlansAsync(userId, rows, cancellationToken);
        var hasMore = rows.Count > pageSize;
        var selected = rows.Take(pageSize).Reverse().ToArray();
        var closed = await ReadResponsesWithClosedBlocksAsync(userId, selected, cancellationToken);
        return new(conversationId.Value, selected.Select(row => new ConversationDisplayTurn(row.TurnId, row.TurnOrder!.Value,
            row.Role, row.CreatedAtUtc, row.Content, closed.GetValueOrDefault(row.Id, row.ResponseJson), row.PreviewOutcomesJson,
            row.ImageObjectKey is null ? null : new($"{row.TurnId}{Path.GetExtension(row.ImageObjectKey)}", row.ImageContentType!, row.ImageSha256!, $"/api/chat/conversations/{conversationId}/images/{row.TurnId}"), AiPlan.Read(row.ResponseJson))).ToArray(),
            hasMore ? selected[0].TurnOrder : null);
    }

    public async Task<StoredConversationImage?> ReadImageAsync(Guid userId, Guid conversationId, Guid turnId, CancellationToken cancellationToken = default)
    {
        var row = await db.ConversationTurns.AsNoTracking().SingleOrDefaultAsync(row => row.UserId == userId
            && row.ConversationId == conversationId && row.TurnId == turnId && row.Role == "user", cancellationToken);
        if (row?.ImageObjectKey is null) return null;
        var stream = await storage.ReadPrivateAsync(row.ImageObjectKey, cancellationToken);
        return new(new VerifiedConversationImageStream(stream, row.ImageSha256!), row.ImageContentType!);
    }

    public async Task<bool> DeleteAsync(Guid userId, Guid conversationId, CancellationToken cancellationToken = default) =>
        (await DeleteManyAsync(userId, [conversationId], cancellationToken)).Count > 0;

    public async Task<IReadOnlyList<Guid>> DeleteManyAsync(Guid userId, IReadOnlyList<Guid> conversationIds, CancellationToken cancellationToken = default)
    {
        var requested = conversationIds.Distinct().ToList();
        var deleted = await work.ExecuteInTransactionAsync(async token =>
        {
            await work.AcquireUserRowLockAsync(userId, token);
            var query = db.ConversationTurns.Where(row => row.UserId == userId && requested.Contains(row.ConversationId!.Value));
            var withTurns = await query.Select(row => row.ConversationId!.Value).Distinct().ToListAsync(token);
            var cleanups = await db.ConversationObjectCleanups
                .Where(row => row.UserId == userId && requested.Contains(row.ConversationId))
                .Select(row => row.ConversationId).ToListAsync(token);
            if (withTurns.Count == 0) return cleanups;
            db.ConversationObjectCleanups.AddRange(withTurns.Except(cleanups).Select(id => ConversationObjectCleanup.Create(userId, id)));
            var turnIds = query.Select(row => row.TurnId);
            await db.ChatTurns.Where(row => row.UserId == userId && turnIds.Contains(row.Id)).ExecuteDeleteAsync(token);
            await query.ExecuteDeleteAsync(token);
            await db.ConversationOffers.Where(row => row.UserId == userId && requested.Contains(row.ConversationId)).ExecuteDeleteAsync(token);
            await db.PendingAgentOperations.Where(row => row.UserId == userId && requested.Contains(row.ConversationId!.Value)).ExecuteDeleteAsync(token);
            await work.SaveChangesAsync(token);
            return withTurns.Union(cleanups).ToList();
        }, cancellationToken);
        var cleaned = new List<Guid>();
        try
        {
            foreach (var conversationId in deleted)
            {
                await storage.DeleteConversationObjectsAsync(userId, conversationId, CancellationToken.None);
                cleaned.Add(conversationId);
            }
        }
        finally
        {
            if (cleaned.Count > 0)
                await db.ConversationObjectCleanups.Where(row => row.UserId == userId && cleaned.Contains(row.ConversationId))
                    .ExecuteDeleteAsync(CancellationToken.None);
        }
        return deleted;
    }
}
