using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Orbit.Domain.Entities;
using Orbit.Application.Chat;
using Orbit.Application.Common;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Domain.ValueObjects;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Services;

public class PendingAgentOperationStore(
    OrbitDbContext dbContext,
    IOptions<AgentPlatformSettings> settings,
    IFeatureFlagService? flags = null) : IPendingAgentOperationStore
{
    private readonly AgentPlatformSettings _settings = settings.Value;

    public async Task<PendingAgentOperation> CreateAsync(
        Guid userId,
        AgentCapability capability,
        string operationId,
        string argumentsJson,
        string summary,
        string operationFingerprint,
        AgentExecutionSurface surface,
        PendingOperationConversation? conversation = null)
    {
        if (conversation is not { UsesServerHistory: true })
            return await CreateCoreAsync(userId, capability, operationId, argumentsJson, summary, operationFingerprint, surface, conversation);
        return await ConversationWriteFence.ExecuteAsync(dbContext, [userId], async () =>
        {
            var user = await dbContext.Users.AsNoTracking().SingleOrDefaultAsync(user => user.Id == userId);
            if (user is null || user.IsDeactivated || user.ConversationHistoryClearedAtUtc >= conversation.StartedAtUtc
                || conversation.ExistingConversation && !await dbContext.ConversationTurns.AsNoTracking()
                    .AnyAsync(turn => turn.UserId == userId && turn.ConversationId == conversation.Id))
                throw new ConversationErasedException();
            return await CreateCoreAsync(userId, capability, operationId, argumentsJson, summary, operationFingerprint, surface, conversation);
        });
    }

    private async Task<PendingAgentOperation> CreateCoreAsync(Guid userId, AgentCapability capability, string operationId,
        string argumentsJson, string summary, string operationFingerprint, AgentExecutionSurface surface,
        PendingOperationConversation? conversation)
    {
        PendingOperationActionKeys.GetRequired(operationId, argumentsJson);

        var conversationId = conversation?.Id;
        var startedAtUtc = conversation?.StartedAtUtc;
        var existing = await dbContext.PendingAgentOperations
            .Where(item =>
                item.ArgumentSchemaVersion == PendingAgentOperationState.CurrentArgumentSchemaVersion &&
                item.UserId == userId &&
                item.ConversationId == conversationId &&
                (!startedAtUtc.HasValue || item.CreatedAtUtc == startedAtUtc) &&
                item.CapabilityId == capability.Id &&
                item.OperationFingerprint == operationFingerprint &&
                item.ConsumedAtUtc == null &&
                item.ExpiresAtUtc > DateTime.UtcNow)
            .OrderByDescending(item => item.CreatedAtUtc)
            .FirstOrDefaultAsync();

        if (existing is not null)
            return Map(existing);

        var entity = PendingAgentOperationState.Create(new PendingAgentOperationStateCreateRequest
        {
            UserId = userId,
            Capability = capability,
            OperationId = operationId,
            ArgumentsJson = argumentsJson,
            Summary = summary,
            OperationFingerprint = operationFingerprint,
            Surface = surface,
            Conversation = conversation,
            ExpiresAtUtc = DateTime.UtcNow.AddMinutes(Math.Max(1, _settings.PendingOperationTtlMinutes))
        });

        dbContext.PendingAgentOperations.Add(entity);
        await SaveChangesWithConversationOutcomesAsync();

        return Map(entity);
    }

    public async Task<IReadOnlyList<PendingAgentOperationPreview>> GetLastConversationPreviewsAsync(
        Guid userId, Guid conversationId, CancellationToken cancellationToken = default)
    {
        if (userId == Guid.Empty || conversationId == Guid.Empty) return [];
        var query = dbContext.PendingAgentOperations.AsNoTracking().Where(item => item.UserId == userId
            && item.ConversationId == conversationId && item.Surface == AgentExecutionSurface.Chat
            && item.ArgumentSchemaVersion == PendingAgentOperationState.CurrentArgumentSchemaVersion
            && item.PreviewFingerprint != null);
        var latestAtUtc = await query.OrderByDescending(item => item.CreatedAtUtc)
            .Select(item => (DateTime?)item.CreatedAtUtc).FirstOrDefaultAsync(cancellationToken);
        if (latestAtUtc is null) return [];
        var batch = await query.Where(item => item.CreatedAtUtc == latestAtUtc).OrderBy(item => item.Id)
            .ToListAsync(cancellationToken);
        var members = batch.Where(item => item.OperationId == AccountChangeSet.OperationName)
            .SelectMany(item => AccountChangeSet.Reservations(ParseArguments(item.ArgumentsJson)))
            .Select(item => item.PendingOperationId).ToHashSet();
        var nowAtUtc = TimeProvider.System.GetUtcNow().UtcDateTime;
        return batch.Where(item => !members.Contains(item.Id)).Select(item => ConversationPreview(item, nowAtUtc)).ToArray();
    }

    private static PendingAgentOperationPreview ConversationPreview(PendingAgentOperationState state, DateTime nowAtUtc)
    {
        var outcome = state.ConsumedAtUtc.HasValue ? state.ConfirmationTokenHash is null ? "rejected" : "approved"
            : state.ConfirmedAtUtc.HasValue ? "approved"
            : state.IsExpired(nowAtUtc) ? "expired"
            : state.RevisionNumber > 1 ? "edited" : "pending";
        return new(Map(state), outcome, state.RevisionNumber, ParseArguments(state.ArgumentsJson));
    }

    public async Task<PendingAgentOperationConfirmation?> ConfirmAsync(Guid userId, Guid pendingOperationId)
    {
        var entity = await dbContext.PendingAgentOperations
            .FirstOrDefaultAsync(item => item.Id == pendingOperationId && item.UserId == userId);

        if (entity is null || entity.ArgumentSchemaVersion != PendingAgentOperationState.CurrentArgumentSchemaVersion
            || entity.IsExpired(DateTime.UtcNow) || entity.ConsumedAtUtc.HasValue || await HasChangeSetOwnerAsync(userId, entity.Id))
            return null;

        var confirmationToken = GenerateToken();
        entity.SetConfirmationTokenHash(HashToken(confirmationToken));
        try
        {
            await SaveChangesWithConversationOutcomesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            ResetFailedOutcomeChanges(entity);
            return null;
        }

        return new PendingAgentOperationConfirmation(entity.Id, confirmationToken, entity.ExpiresAtUtc);
    }

    public async Task<PendingAgentOperationExecution?> GetExecutionAsync(Guid userId, Guid pendingOperationId, CancellationToken cancellationToken = default)
    {
        var entity = await dbContext.PendingAgentOperations
            .AsNoTracking()
            .FirstOrDefaultAsync(item => item.Id == pendingOperationId && item.UserId == userId, cancellationToken);

        return entity is null || entity.IsExpired(DateTime.UtcNow) || entity.ConsumedAtUtc.HasValue
            ? null : MapExecution(entity);
    }

    public async Task<IReadOnlyDictionary<Guid, PendingAgentOperationExecution>> GetExecutionsAsync(
        Guid userId, IReadOnlyCollection<Guid> pendingOperationIds, CancellationToken cancellationToken = default)
    {
        if (pendingOperationIds.Count == 0)
            return new Dictionary<Guid, PendingAgentOperationExecution>();
        var ids = pendingOperationIds.Distinct().ToArray();
        var checkedAtUtc = DateTime.UtcNow;
        return (await dbContext.PendingAgentOperations
            .AsNoTracking()
            .Where(item => item.UserId == userId && ids.Contains(item.Id) && item.ConsumedAtUtc == null)
            .ToListAsync(cancellationToken))
            .Where(item => !item.IsExpired(checkedAtUtc))
            .ToDictionary(item => item.Id, MapExecution);
    }

    private static PendingAgentOperationExecution MapExecution(PendingAgentOperationState entity) => new(
        entity.Id,
        entity.CapabilityId,
        entity.OperationId,
        ParseArguments(entity.ArgumentsJson),
        entity.Surface,
        entity.ConfirmationRequirement,
        entity.PreviewFingerprint,
        entity.ArgumentSchemaVersion,
        entity.ExpiresAtUtc,
        PendingOperationActionKeys.GetRequired(entity.OperationId, entity.ArgumentsJson));

    public async Task<IReadOnlyList<PendingAgentOperationExecution>> GetAwaitingAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var checkedAtUtc = TimeProvider.System.GetUtcNow().UtcDateTime;
        var pending = await dbContext.PendingAgentOperations.AsNoTracking()
            .Where(item => item.UserId == userId && item.ConsumedAtUtc == null && item.ConfirmedAtUtc == null
                && item.ExpiresAtUtc > checkedAtUtc && item.ArgumentSchemaVersion == PendingAgentOperationState.CurrentArgumentSchemaVersion)
            .OrderByDescending(item => item.CreatedAtUtc).ThenBy(item => item.Id).ToListAsync(cancellationToken);
        return AwaitingExecutions(pending);
    }

    public async Task<IReadOnlyList<Guid>> GetOpenIdsAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var checkedAtUtc = TimeProvider.System.GetUtcNow().UtcDateTime;
        return await dbContext.PendingAgentOperations.AsNoTracking()
            .Where(item => item.UserId == userId && item.ConsumedAtUtc == null && item.ExpiresAtUtc > checkedAtUtc)
            .Select(item => item.Id).ToListAsync(cancellationToken);
    }

    private static IReadOnlyList<PendingAgentOperationExecution> AwaitingExecutions(IReadOnlyList<PendingAgentOperationState> pending)
    {
        var members = pending.Where(item => item.OperationId == AccountChangeSet.OperationName)
            .SelectMany(item => AccountChangeSet.Reservations(ParseArguments(item.ArgumentsJson)))
            .Select(member => member.PendingOperationId).ToHashSet();
        return pending.Where(item => !members.Contains(item.Id)).Select(item => new PendingAgentOperationExecution(
            item.Id, item.CapabilityId, item.OperationId, ParseArguments(item.ArgumentsJson), item.Surface,
            item.ConfirmationRequirement, item.PreviewFingerprint, item.ArgumentSchemaVersion, item.ExpiresAtUtc,
            PendingOperationActionKeys.GetRequired(item.OperationId, item.ArgumentsJson))).ToArray();
    }

    public async Task<IReadOnlyList<PendingHabitCreation>> GetPendingHabitCreationsAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var checkedAtUtc = TimeProvider.System.GetUtcNow().UtcDateTime;
        var proposals = await dbContext.PendingAgentOperations.AsNoTracking()
            .Where(item => item.UserId == userId && item.ConsumedAtUtc == null && item.ConfirmedAtUtc == null
                && item.ExpiresAtUtc > checkedAtUtc
                && (item.OperationId == "create_habit" || item.OperationId == "bulk_create_habits" || item.OperationId == "create_sub_habit"))
            .ToListAsync(cancellationToken);
        var names = new List<PendingHabitCreation>();
        foreach (var proposal in proposals)
            names.AddRange(HabitCreations(ParseArguments(proposal.ArgumentsJson))
                .Select(item => item with
                {
                    PendingOperationId = proposal.Id,
                    ExpiresAtUtc = proposal.ExpiresAtUtc,
                    ActionKey = PendingOperationActionKeys.GetRequired(proposal.OperationId, proposal.ArgumentsJson)
                }));
        return names;
    }

    public async Task<IReadOnlyList<Guid>?> FindHabitCreationReplacementAsync(Guid userId, string title, Guid? parentHabitId, CancellationToken cancellationToken = default)
    {
        var checkedAtUtc = TimeProvider.System.GetUtcNow().UtcDateTime;
        var pending = await dbContext.PendingAgentOperations.AsNoTracking().Where(item => item.UserId == userId
            && item.ConsumedAtUtc == null && item.ConfirmedAtUtc == null && item.ExpiresAtUtc > checkedAtUtc
            && (item.OperationId == "create_habit" || item.OperationId == "bulk_create_habits" || item.OperationId == "create_sub_habit"))
            .ToListAsync(cancellationToken);
        var matching = new List<Guid>();
        foreach (var item in pending)
        {
            var args = ParseArguments(item.ArgumentsJson);
            if (args.ValueKind != JsonValueKind.Object)
                continue;
            if (HabitCreations(args).Any(item => item.ParentHabitId == parentHabitId
                && HabitNameMatcher.TitleKey(item.Title) == HabitNameMatcher.TitleKey(title)))
            {
                if (HabitCreations(args).Count > 1)
                    return null;
                matching.Add(item.Id);
            }
        }
        return matching;
    }

    private static IReadOnlyList<PendingHabitCreation> HabitCreations(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
            return [];
        var sharedParent = ReadParent(arguments);
        var items = arguments.TryGetProperty("habits", out var habits) && habits.ValueKind == JsonValueKind.Array
            ? habits.EnumerateArray().ToArray() : [arguments];
        return items.Where(item => item.ValueKind == JsonValueKind.Object
                && item.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String)
            .Select(item => new PendingHabitCreation(item.GetProperty("title").GetString()!,
                IsNewParent(item) ? null : item.TryGetProperty("parent_habit_id", out _) ? ReadParent(item) : sharedParent)).ToArray();
    }

    private static bool IsNewParent(JsonElement arguments) =>
        arguments.TryGetProperty(HabitPlacementRecommendation.Argument, out var placement)
        && placement.ValueKind == JsonValueKind.String && placement.GetString() == HabitPlacement.NewParent;

    private static Guid? ReadParent(JsonElement arguments) =>
        arguments.TryGetProperty("parent_habit_id", out var parent) && parent.ValueKind == JsonValueKind.String
            && Guid.TryParse(parent.GetString(), out var id) ? id : null;

    public async Task<bool> IsAwaitingConfirmationAsync(Guid userId, Guid pendingOperationId, CancellationToken cancellationToken = default)
    {
        var checkedAtUtc = TimeProvider.System.GetUtcNow().UtcDateTime;
        return await dbContext.PendingAgentOperations.AsNoTracking().AnyAsync(item => item.Id == pendingOperationId
            && item.UserId == userId && item.ConfirmedAtUtc == null && item.ConsumedAtUtc == null
            && item.ExpiresAtUtc > checkedAtUtc, cancellationToken);
    }

    public async Task<bool> ReviseAsync(Guid userId, Guid pendingOperationId, string expectedFingerprint,
        string argumentsJson, string operationFingerprint, string previewFingerprint,
        PendingOperationChangePreview? revisedPreview = null)
    {
        var entity = await dbContext.PendingAgentOperations.FirstOrDefaultAsync(item =>
            item.Id == pendingOperationId && item.UserId == userId);
        var checkedAtUtc = DateTime.UtcNow;
        var revisedPreviewJson = revisedPreview is not null
            && string.Equals(revisedPreview.PreviewFingerprint, previewFingerprint, StringComparison.Ordinal)
                ? PendingOperationExecutionJson.SerializePreview(revisedPreview) : null;
        if (entity is null || entity.ArgumentSchemaVersion != PendingAgentOperationState.CurrentArgumentSchemaVersion
            || entity.OperationFingerprint != expectedFingerprint
            || !entity.Revise(argumentsJson, operationFingerprint, previewFingerprint, checkedAtUtc, revisedPreviewJson,
                revisedByPerson: revisedPreview is not null))
            return false;

        try
        {
            await SaveChangesWithConversationOutcomesAsync();
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            ResetFailedOutcomeChanges(entity);
            return false;
        }
    }

    public async Task<PendingAgentOperationRevision?> GetRevisionAsync(Guid userId, Guid pendingOperationId, CancellationToken cancellationToken = default) =>
        (await dbContext.PendingAgentOperations.AsNoTracking()
            .FirstOrDefaultAsync(item => item.Id == pendingOperationId && item.UserId == userId, cancellationToken))?.CurrentRevision();

    public async Task<bool> RestoreAsync(Guid userId, Guid pendingOperationId, string expectedFingerprint, PendingAgentOperationRevision revision)
    {
        var entity = await dbContext.PendingAgentOperations.FirstOrDefaultAsync(item =>
            item.Id == pendingOperationId && item.UserId == userId);
        var checkedAtUtc = DateTime.UtcNow;
        if (entity is null || entity.OperationFingerprint != expectedFingerprint || !entity.Restore(revision, checkedAtUtc))
            return false;

        try
        {
            await SaveChangesWithConversationOutcomesAsync();
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            ResetFailedOutcomeChanges(entity);
            return false;
        }
    }

    public Task<bool> CancelAsync(Guid userId, Guid pendingOperationId, string expectedFingerprint) =>
        CloseAsync(userId, pendingOperationId, expectedFingerprint, (entity, cancelledAtUtc) => entity.Cancel(cancelledAtUtc), []);

    public async Task<bool> CancelAllAsync(Guid userId, IReadOnlyList<(Guid PendingOperationId, string ExpectedFingerprint)> operations)
    {
        if (operations.Count == 0)
            return true;
        if (operations.Count == 1)
            return await CancelAsync(userId, operations[0].PendingOperationId, operations[0].ExpectedFingerprint);
        var expected = operations.GroupBy(item => item.PendingOperationId)
            .ToDictionary(group => group.Key, group => group.Last().ExpectedFingerprint);
        if (expected.Count != operations.Count || await HasAnyChangeSetOwnerAsync(userId, expected.Keys))
            return false;
        var ids = expected.Keys.ToArray();
        var entities = await dbContext.PendingAgentOperations
            .Where(item => item.UserId == userId && ids.Contains(item.Id))
            .ToListAsync();
        if (entities.Count != expected.Count)
            return false;
        var cancelledAtUtc = DateTime.UtcNow;
        var closed = new List<PendingAgentOperationState>(entities.Count);
        foreach (var entity in entities)
        {
            if (entity.OperationFingerprint != expected[entity.Id] || !entity.Cancel(cancelledAtUtc))
            {
                foreach (var previous in closed)
                    ResetFailedOutcomeChanges(previous);
                return false;
            }
            closed.Add(entity);
            if (entity.OperationId == AccountChangeSet.OperationName)
                closed.AddRange(await CloseChangeSetMembersAsync(entity, cancelledAtUtc, (member, at) => member.Cancel(at), []));
        }
        try
        {
            await SaveChangesWithConversationOutcomesAsync();
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            foreach (var entity in closed)
                ResetFailedOutcomeChanges(entity);
            return false;
        }
    }

    public Task<bool> WithdrawAsync(Guid userId, Guid pendingOperationId, string expectedFingerprint,
        IReadOnlyCollection<Guid>? releasedMemberIds = null) =>
        CloseAsync(userId, pendingOperationId, expectedFingerprint, (entity, cancelledAtUtc) => entity.Withdraw(cancelledAtUtc),
            releasedMemberIds ?? []);

    private async Task<bool> CloseAsync(Guid userId, Guid pendingOperationId, string expectedFingerprint,
        Func<PendingAgentOperationState, DateTime, bool> close, IReadOnlyCollection<Guid> releasedMemberIds)
    {
        var entity = await dbContext.PendingAgentOperations.FirstOrDefaultAsync(item =>
            item.Id == pendingOperationId && item.UserId == userId);
        var cancelledAtUtc = DateTime.UtcNow;
        if (entity is null || entity.OperationFingerprint != expectedFingerprint
            || await HasChangeSetOwnerAsync(userId, pendingOperationId)
            || !close(entity, cancelledAtUtc))
            return false;
        var closedMembers = entity.OperationId == AccountChangeSet.OperationName
            ? await CloseChangeSetMembersAsync(entity, cancelledAtUtc, close, releasedMemberIds) : [];
        try
        {
            await SaveChangesWithConversationOutcomesAsync();
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            foreach (var member in closedMembers)
                ResetFailedOutcomeChanges(member);
            ResetFailedOutcomeChanges(entity);
            return false;
        }
    }

    private Task<bool> HasChangeSetOwnerAsync(Guid userId, Guid pendingOperationId) =>
        HasAnyChangeSetOwnerAsync(userId, [pendingOperationId]);

    private async Task<bool> HasAnyChangeSetOwnerAsync(Guid userId, IReadOnlyCollection<Guid> pendingOperationIds)
    {
        var checkedAtUtc = TimeProvider.System.GetUtcNow().UtcDateTime;
        return (await dbContext.PendingAgentOperations.AsNoTracking().Where(item => item.UserId == userId
                && item.OperationId == AccountChangeSet.OperationName && item.ConsumedAtUtc == null && item.ExpiresAtUtc > checkedAtUtc)
            .Select(item => item.ArgumentsJson).ToListAsync())
            .Any(json => AccountChangeSet.Reservations(ParseArguments(json))
                .Any(member => pendingOperationIds.Contains(member.PendingOperationId)));
    }

    /// <summary>
    /// Closes each member that a closed change set still reserves in the same way as the change set: a cancel cancels it,
    /// and a withdrawal withdraws it. A released member stays open on its own. Returns the members that it closed, so a
    /// failed save can drop their closes with the close of the change set.
    /// </summary>
    private async Task<List<PendingAgentOperationState>> CloseChangeSetMembersAsync(PendingAgentOperationState owner, DateTime cancelledAtUtc,
        Func<PendingAgentOperationState, DateTime, bool> close, IReadOnlyCollection<Guid> releasedMemberIds)
    {
        var reservations = AccountChangeSet.Reservations(ParseArguments(owner.ArgumentsJson))
            .Where(member => !releasedMemberIds.Contains(member.PendingOperationId)).ToDictionary(member => member.PendingOperationId);
        var ids = reservations.Keys.ToArray();
        var closed = new List<PendingAgentOperationState>();
        foreach (var member in await dbContext.PendingAgentOperations.Where(item => item.UserId == owner.UserId
            && ids.Contains(item.Id) && item.ConsumedAtUtc == null).ToListAsync())
            if (member.OperationFingerprint == reservations[member.Id].Fingerprint && close(member, cancelledAtUtc))
                closed.Add(member);
        return closed;
    }

    public async Task<PendingAgentOperationExecution?> GetConfirmedExecutionAsync(Guid userId, string capabilityId,
        string operationFingerprint, string confirmationToken, CancellationToken cancellationToken = default)
    {
        var hash = HashToken(confirmationToken);
        var checkedAtUtc = TimeProvider.System.GetUtcNow().UtcDateTime;
        var entity = await dbContext.PendingAgentOperations.AsNoTracking().FirstOrDefaultAsync(item => item.UserId == userId
            && item.CapabilityId == capabilityId && item.OperationFingerprint == operationFingerprint
            && item.ConfirmationTokenHash == hash && item.ConfirmedAtUtc != null
            && item.ConsumedAtUtc == null && item.ExpiresAtUtc > checkedAtUtc, cancellationToken);
        return entity is null ? null : new PendingAgentOperationExecution(entity.Id, entity.CapabilityId,
            entity.OperationId, ParseArguments(entity.ArgumentsJson), entity.Surface,
            entity.ConfirmationRequirement, entity.PreviewFingerprint, entity.ArgumentSchemaVersion, entity.ExpiresAtUtc, PendingOperationActionKeys.GetRequired(entity.OperationId, entity.ArgumentsJson));
    }

    public async Task<bool> TryConsumeFreshConfirmationAsync(
        Guid userId,
        string capabilityId,
        string operationFingerprint,
        string confirmationToken,
        bool requireStepUp)
    {
        var tokenHash = HashToken(confirmationToken);
        var entity = await dbContext.PendingAgentOperations
            .Where(item =>
                item.UserId == userId &&
                item.CapabilityId == capabilityId &&
                item.OperationFingerprint == operationFingerprint &&
                item.ConfirmationTokenHash == tokenHash)
            .OrderByDescending(item => item.CreatedAtUtc)
            .FirstOrDefaultAsync();

        if (entity is null
            || (entity.OperationId != AccountChangeSet.OperationName && await HasChangeSetOwnerAsync(userId, entity.Id))
            || !entity.IsUsable(capabilityId, operationFingerprint, requireStepUp, DateTime.UtcNow))
            return false;

        entity.MarkConsumed();
        try
        {
            await SaveChangesWithConversationOutcomesAsync();
            return true;
        }
        catch (DbUpdateConcurrencyException exception) when (
            exception.Entries.Any(entry => ReferenceEquals(entry.Entity, entity)))
        {
            ResetFailedOutcomeChanges(entity);
            return false;
        }
    }

    public async Task<bool> RecordExecutionAsync(Guid userId, Guid pendingOperationId, AgentOperationResult operation)
    {
        var entity = dbContext.PendingAgentOperations.Local.FirstOrDefault(item => item.Id == pendingOperationId && item.UserId == userId)
            ?? await dbContext.PendingAgentOperations.FirstOrDefaultAsync(item => item.Id == pendingOperationId && item.UserId == userId);
        if (entity is null || !entity.RecordExecution(PendingOperationExecutionJson.Serialize(operation)))
            return false;
        try
        {
            await SaveChangesWithConversationOutcomesAsync();
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            ResetFailedOutcomeChanges(entity);
            return false;
        }
    }

    private void ResetFailedOutcomeChanges(PendingAgentOperationState entity)
    {
        dbContext.Entry(entity).State = EntityState.Detached;
        foreach (var entry in dbContext.ChangeTracker.Entries<ConversationTurn>().Where(entry => entry.State == EntityState.Modified
            && entry.Entity.UserId == entity.UserId && entry.Entity.ConversationId == entity.ConversationId).ToArray())
            entry.State = EntityState.Detached;
    }

    private async Task SaveChangesWithConversationOutcomesAsync()
    {
        var changed = dbContext.ChangeTracker.Entries<PendingAgentOperationState>()
            .Where(entry => entry.State == EntityState.Modified && entry.Entity.ConversationId != null)
            .Select(entry => entry.Entity).ToArray();
        var recorded = new HashSet<Guid>();
        foreach (var userId in changed.Select(state => state.UserId).Distinct())
            if (flags is not null && (await flags.ResolveForUserAsync(userId))
                .Any(flag => flag.Key == FeatureFlagKeys.AiConversationRecording && flag.Enabled))
                recorded.Add(userId);
        var groups = changed.Where(state => recorded.Contains(state.UserId))
            .GroupBy(state => new { state.UserId, state.ConversationId }).ToArray();
        if (groups.Length == 0)
        {
            await dbContext.SaveChangesAsync();
            return;
        }
        await ConversationWriteFence.ExecuteAsync(dbContext, groups.Select(group => group.Key.UserId).Distinct().ToArray(), async () =>
        {
            var patches = new List<ConversationOutcomeWriter.Patch>();
            foreach (var group in groups)
            {
                var earliestAtUtc = group.Min(state => state.CreatedAtUtc);
                foreach (var entry in dbContext.ChangeTracker.Entries<ConversationTurn>().Where(entry =>
                    entry.State != EntityState.Added && entry.Entity.UserId == group.Key.UserId
                    && entry.Entity.ConversationId == group.Key.ConversationId && entry.Entity.Role == "assistant").ToArray())
                    entry.State = EntityState.Detached;
                var previews = group.Select(ConversationTurnRecorder.Preview).ToDictionary(preview => preview.PendingOperationId);
                var rows = await dbContext.ConversationTurns.AsNoTracking().Where(turn => turn.UserId == group.Key.UserId
                    && turn.ConversationId == group.Key.ConversationId && turn.Role == "assistant"
                    && turn.CreatedAtUtc >= earliestAtUtc)
                    .Select(turn => new { turn.Id, turn.PreviewOutcomesJson, turn.ResponseJson }).ToArrayAsync();
                foreach (var row in rows)
                {
                    var values = JsonSerializer.Deserialize<List<ConversationPreviewOutcome>>(row.PreviewOutcomesJson) ?? [];
                    if (!values.Any(value => previews.ContainsKey(value.PendingOperationId))) continue;
                    var updated = values.Select(value => previews.GetValueOrDefault(value.PendingOperationId, value)).ToArray();
                    var plan = AiPlan.Read(row.ResponseJson);
                    foreach (var preview in updated)
                        plan = plan?.PreviewOutcome(preview.PendingOperationId, preview.Outcome);
                    patches.Add(new(row.Id, JsonSerializer.Serialize(updated), AiPlan.Write(row.ResponseJson, plan)));
                }
            }
            if (dbContext.Database.IsRelational())
            {
                var saved = await dbContext.SaveChangesAsync(acceptAllChangesOnSuccess: false);
                await ConversationOutcomeWriter.ApplyAsync(dbContext, patches);
                return saved;
            }
            await ConversationOutcomeWriter.ApplyAsync(dbContext, patches);
            return await dbContext.SaveChangesAsync(acceptAllChangesOnSuccess: false);
        });
        dbContext.ChangeTracker.AcceptAllChanges();
    }

    private static PendingAgentOperation Map(PendingAgentOperationState entity)
    {
        return new PendingAgentOperation(
            entity.Id,
            entity.CapabilityId,
            entity.DisplayName,
            entity.Summary,
            entity.RiskClass,
            entity.ConfirmationRequirement,
            entity.ExpiresAtUtc,
            ActionKey: PendingOperationActionKeys.GetRequired(entity.OperationId, entity.ArgumentsJson));
    }

    private static JsonElement ParseArguments(string argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
            return JsonDocument.Parse("{}").RootElement.Clone();

        try
        {
            return JsonDocument.Parse(argumentsJson).RootElement.Clone();
        }
        catch (JsonException)
        {
            return JsonDocument.Parse("{}").RootElement.Clone();
        }
    }

    private static string GenerateToken()
    {
        var random = RandomNumberGenerator.GetBytes(24);
        return $"agc_{Convert.ToBase64String(random).Replace("+", "-").Replace("/", "_").TrimEnd('=')}";
    }

    private static string HashToken(string confirmationToken)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(confirmationToken));
        return Convert.ToHexString(bytes);
    }
}
