using Microsoft.Extensions.Logging;
using System.Security.Cryptography;
using System.Text.Json;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Validators;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Events;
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
    ILogger<ConversationTurnRecorder> logger,
    IAccountEventCollector? events = null) : IConversationTurnRecorder
{
    public const int HistoryRows = 40;
    public const int ImageHistoryRows = 6;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public async Task<bool> RecordAsync(ConversationTurnCapture turn, CancellationToken cancellationToken = default)
    {
        if (!(await flags.GetEnabledKeysForUserAsync(turn.UserId, cancellationToken, forceRefresh: true)).Contains(FeatureFlagKeys.AiConversationRecording))
            return false;
        await new ConversationTurnCaptureValidator().ValidateAndThrowAsync(turn, cancellationToken);
        var conversationId = turn.ConversationId ?? turn.TurnId;
        Guid? movedFrom = null;
        while (true)
        {
            if (await db.ConversationTurns.AsNoTracking().AnyAsync(row => row.UserId == turn.UserId
                && row.ConversationId == conversationId && row.TurnId == turn.TurnId, cancellationToken))
                return Placed(turn, conversationId, true);
            var (imageKey, imageSha256) = ImageMetadata(turn, conversationId);
            var uploaded = false;
            var outcome = new RowsOutcome(false, conversationId);
            try
            {
                if (imageKey is not null)
                {
                    await storage.PutPrivateAsync(imageKey, turn.ImageMimeType!, turn.ImageData!, cancellationToken);
                    uploaded = true;
                }
                outcome = await RecordRowsAsync(turn, conversationId, movedFrom, imageKey, imageSha256, cancellationToken);
            }
            finally
            {
                if (uploaded && !outcome.Recorded)
                    await storage.DeletePrivateAsync(imageKey!, CancellationToken.None);
            }
            if (!outcome.Retry)
                return Placed(turn, outcome.ConversationId, outcome.Recorded);
            movedFrom = conversationId;
            conversationId = outcome.ConversationId;
        }
    }

    private static bool Placed(ConversationTurnCapture turn, Guid conversationId, bool recorded)
    {
        if (recorded && turn.Placement is { } placement)
            placement.ConversationId = conversationId;
        return recorded;
    }

    private readonly record struct RowsOutcome(bool Recorded, Guid ConversationId, bool Retry = false);

    public Task<Guid?> FindLatestConversationIdAsync(Guid userId, CancellationToken cancellationToken = default) =>
        db.ConversationTurns.AsNoTracking().Where(row => row.UserId == userId && row.ConversationId != null)
            .OrderByDescending(row => row.CreatedAtUtc).ThenByDescending(row => row.Id)
            .Select(row => row.ConversationId).FirstOrDefaultAsync(cancellationToken);

    /// <summary>
    /// A person has one conversation. Two devices that knew no conversation can each send a first message at the same moment,
    /// so the user row lock decides again: a new id with no turns joins the latest conversation, and the previews and offers of
    /// the turn move with it. A turn with an image returns the id to join, so that its image is stored again outside the lock.
    /// </summary>
    private Task<RowsOutcome> RecordRowsAsync(ConversationTurnCapture turn, Guid conversationId, Guid? movedFrom,
        string? imageKey, string? imageSha256, CancellationToken cancellationToken)
    {
        return work.ExecuteInTransactionAsync(async token =>
        {
            await work.AcquireUserRowLockAsync(turn.UserId, token);
            if (!(await flags.GetEnabledKeysForUserAsync(turn.UserId, token, forceRefresh: true)).Contains(FeatureFlagKeys.AiConversationRecording))
                return new RowsOutcome(false, conversationId);
            await new ConversationTurnCaptureValidator().ValidateAndThrowAsync(turn, token);
            if (!encryption.IsConfigured || !db.HasEncryptionService)
                throw new InvalidOperationException("Conversation storage requires configured field encryption.");
            var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(user => user.Id == turn.UserId, token);
            if (!CanRecord(user, turn.CreatedAtUtc))
                return new RowsOutcome(false, conversationId);
            var query = db.ConversationTurns.Where(row => row.UserId == turn.UserId && row.ConversationId == conversationId);
            var started = await query.AnyAsync(token);
            if (turn.ExistingConversation && movedFrom is null && !started)
                return new RowsOutcome(false, conversationId);
            if (await db.ConversationTurns.AnyAsync(row => row.ConversationId == conversationId && row.UserId != turn.UserId, token))
                throw new InvalidOperationException("Conversation is unavailable.");
            if (await query.AnyAsync(row => row.TurnId == turn.TurnId, token))
                return new RowsOutcome(true, conversationId);
            var joined = await JoinAsync(turn, conversationId, movedFrom, started, imageKey is not null, token);
            if (joined.Retry)
                return joined;
            conversationId = joined.ConversationId;
            query = db.ConversationTurns.Where(row => row.UserId == turn.UserId && row.ConversationId == conversationId);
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
                conversationId, order + 1, summaries, outcomes);
            if (userRow.IsFailure || assistantRow.IsFailure)
                throw new InvalidOperationException(userRow.IsFailure ? userRow.Error : assistantRow.Error);
            db.ConversationTurns.AddRange(userRow.Value, assistantRow.Value);
            await work.SaveChangesAsync(token);
            return new RowsOutcome(true, conversationId);
        }, cancellationToken);
    }

    private async Task<RowsOutcome> JoinAsync(ConversationTurnCapture turn, Guid conversationId, Guid? movedFrom, bool started,
        bool hasImage, CancellationToken token)
    {
        if (movedFrom is { } source)
        {
            await MoveTurnStateAsync(turn, source, conversationId, token);
            return new RowsOutcome(false, conversationId);
        }
        if (started || await FindLatestConversationIdAsync(turn.UserId, token) is not { } latest || latest == conversationId)
            return new RowsOutcome(false, conversationId);
        if (hasImage)
            return new RowsOutcome(false, latest, Retry: true);
        await MoveTurnStateAsync(turn, conversationId, latest, token);
        return new RowsOutcome(false, latest);
    }

    private async Task MoveTurnStateAsync(ConversationTurnCapture turn, Guid from, Guid to, CancellationToken token)
    {
        await db.PendingAgentOperations.Where(item => item.UserId == turn.UserId && item.ConversationId == from
                && item.CreatedAtUtc == turn.CreatedAtUtc)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.ConversationId, to), token);
        var taken = db.ConversationOffers.Where(offer => offer.UserId == turn.UserId && offer.ConversationId == to)
            .Select(offer => offer.OfferKey);
        await db.ConversationOffers.Where(offer => offer.UserId == turn.UserId && offer.ConversationId == from
                && taken.Contains(offer.OfferKey))
            .ExecuteDeleteAsync(token);
        await db.ConversationOffers.Where(offer => offer.UserId == turn.UserId && offer.ConversationId == from)
            .ExecuteUpdateAsync(setters => setters.SetProperty(offer => offer.ConversationId, to), token);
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
                messages.Add(new(ChatHistoryMessage.AssistantRole, row.Content ?? string.Empty) { Order = (int)(row.TurnOrder ?? 0) });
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
            messages.Add(new(row.Role, row.Content ?? string.Empty) { Order = (int)(row.TurnOrder ?? 0), ImageData = bytes, ImageMimeType = row.ImageContentType });
        }
        return Result.Success(new StoredConversationHistory(rows.Count > 0, messages));
    }

    public async Task<ConversationPage?> GetLatestAsync(Guid userId, Guid? conversationId, long? beforeOrder, int pageSize,
        CancellationToken cancellationToken = default)
    {
        conversationId ??= await FindLatestConversationIdAsync(userId, cancellationToken);
        if (conversationId is null) return null;
        var rows = await db.ConversationTurns.AsNoTracking().Where(row => row.UserId == userId && row.ConversationId == conversationId
            && (!beforeOrder.HasValue || row.TurnOrder < beforeOrder))
            .OrderByDescending(row => row.TurnOrder).Take(pageSize + 1).ToListAsync(cancellationToken);
        if (rows.Count == 0) return null;
        await ReconcilePlansAsync(userId, rows, cancellationToken);
        var hasMore = rows.Count > pageSize;
        var selected = rows.Take(pageSize).Reverse().ToArray();
        var closed = await ReadResponsesWithBlockStatesAsync(userId, selected, cancellationToken);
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
            foreach (var conversationId in withTurns)
                events?.MarkConversation(userId, conversationId, "delete");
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
