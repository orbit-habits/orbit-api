using MediatR;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Caching.Memory;
using Orbit.Application.Common;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Habits.Commands;

public record BulkMoveHabitParentItem(Guid HabitId) : IBulkHabitItem;

/// <summary>One habit and the parent it moves under, or <c>null</c> to make it top-level.</summary>
public record BulkMoveHabitParentTarget(Guid HabitId, Guid? ParentId);

/// <summary>
/// Moves habits under a parent. <paramref name="ParentId"/> is the one parent of every habit in
/// <paramref name="HabitIds"/>. When <paramref name="Targets"/> is set, it replaces both and each target names its own parent.
/// </summary>
public record BulkMoveHabitParentCommand(
    Guid UserId,
    IReadOnlyList<Guid> HabitIds,
    Guid? ParentId,
    IReadOnlyList<BulkMoveHabitParentTarget>? Targets = null) : IRequest<Result<BulkMoveHabitParentResult>>, IBulkHabitCommand<BulkMoveHabitParentItem>
{
    IReadOnlyList<BulkMoveHabitParentItem> IBulkHabitCommand<BulkMoveHabitParentItem>.Items =>
        Targets?.Select(target => new BulkMoveHabitParentItem(target.HabitId)).ToList()
        ?? HabitIds?.Select(id => new BulkMoveHabitParentItem(id)).ToList() ?? [];
}

public record BulkMoveHabitParentResult(IReadOnlyList<BulkMoveHabitParentItemResult> Results);

public record BulkMoveHabitParentItemResult(
    int Index,
    BulkItemStatus Status,
    Guid HabitId,
    string? Error = null,
    string? ErrorCode = null) : IBulkItemResult
{
    [JsonIgnore]
    public IReadOnlyList<object?> ErrorArgs { get; init; } = Array.Empty<object?>();
}

public class BulkMoveHabitParentCommandHandler(
    IGenericRepository<Habit> habitRepository,
    IAppConfigService appConfigService,
    IUserStreakService userStreakService,
    IUnitOfWork unitOfWork,
    IUserDateService userDateService,
    IMemoryCache cache) : IRequestHandler<BulkMoveHabitParentCommand, Result<BulkMoveHabitParentResult>>
{
    public async Task<Result<BulkMoveHabitParentResult>> Handle(
        BulkMoveHabitParentCommand request, CancellationToken cancellationToken)
    {
        var results = new List<BulkMoveHabitParentItemResult>();
        await HabitCeilingLock.ExecuteAsync(unitOfWork, request.UserId, async ct =>
        {
            results.Clear();
            var habits = await habitRepository.FindTrackedAsync(h => h.UserId == request.UserId, ct);
            var moves = request.Targets
                ?? [.. request.HabitIds.Select(id => new BulkMoveHabitParentTarget(id, request.ParentId))];
            var plan = new MovePlan(habits, moves);

            plan.Settle(
                await appConfigService.GetAsync(AppConfigKeys.MaxHabitDepth, AppConstants.MaxHabitDepth, ct),
                await appConfigService.GetAsync(AppConfigKeys.FreeMaxHabits, AppConstants.DefaultFreeMaxHabits, ct));

            for (var index = 0; index < moves.Count; index++)
            {
                var id = moves[index].HabitId;
                if (plan.Errors.TryGetValue(id, out var error))
                    results.Add(new(index, BulkItemStatus.Failed, id, error.Message, error.Code) { ErrorArgs = error.Args });
                else
                {
                    plan.HabitsById[id].SetParentHabitId(plan.TargetOf[id]);
                    results.Add(new(index, BulkItemStatus.Success, id));
                }
            }

            await unitOfWork.SaveChangesAsync(ct);
            if (results.Any(r => r.Status == BulkItemStatus.Success))
                await ConcurrencyRetry.SaveWithRetryAsync(unitOfWork,
                    c => userStreakService.RecalculateAsync(request.UserId, cancellationToken: c), ct);
        }, cancellationToken);

        var today = await userDateService.GetUserTodayAsync(request.UserId, cancellationToken);
        await CacheInvalidationHelper.InvalidateUserAiCachesAsync(cache, request.UserId, today);
        return Result.Success(new BulkMoveHabitParentResult(results));
    }

    /// <summary>The habits of one bulk move, with the parent of each, the candidates still allowed and the errors so far.</summary>
    private sealed class MovePlan
    {
        private readonly IReadOnlyList<Habit> habits;
        private readonly Dictionary<Guid, Guid?> parentsById;

        public MovePlan(IReadOnlyList<Habit> habits, IReadOnlyList<BulkMoveHabitParentTarget> moves)
        {
            this.habits = habits;
            HabitsById = habits.ToDictionary(h => h.Id);
            parentsById = habits.ToDictionary(h => h.Id, h => h.ParentHabitId);
            foreach (var move in moves)
                TargetOf.TryAdd(move.HabitId, move.ParentId);
            foreach (var (id, targetId) in TargetOf)
                Admit(id, targetId);
        }

        public Dictionary<Guid, Habit> HabitsById { get; }
        public Dictionary<Guid, Guid?> TargetOf { get; } = [];
        public HashSet<Guid> Candidates { get; } = [];
        public Dictionary<Guid, AppError> Errors { get; } = [];

        private void Admit(Guid id, Guid? targetId)
        {
            var parent = targetId is { } parentId ? HabitsById.GetValueOrDefault(parentId) : null;
            if (!HabitsById.TryGetValue(id, out var habit))
                Errors[id] = ErrorMessages.HabitNotFound;
            else if (id == targetId)
                Errors[id] = ErrorMessages.SelfParent;
            else if (targetId is not null && parent is null)
                Errors[id] = ErrorMessages.TargetParentNotFound;
            else if (parent is not null && (parent.Schedule == HabitSchedule.General) != (habit.Schedule == HabitSchedule.General))
                Errors[id] = ErrorMessages.GeneralMismatchWithParent;
            else
            {
                Candidates.Add(id);
                parentsById[id] = targetId;
            }
        }

        /// <summary>
        /// Runs the checks until one pass rejects nothing. A rejection puts a habit back under its stored parent, which
        /// can break a check that an earlier pass approved, so every pass starts with the loop check and each check
        /// stops at its first rejection.
        /// </summary>
        public void Settle(int maxDepth, int maxHabits)
        {
            while (RejectCycle() || RejectTooDeep(maxDepth) || RejectFullParent() || RejectOverLimitPromotion(maxHabits))
            {
            }
        }

        private bool RejectCycle()
        {
            foreach (var id in Candidates)
            {
                if (TargetOf[id] is not { } targetId || !HabitHierarchy.WouldCreateCycle(id, targetId, parentsById))
                    continue;
                Reject(id, ErrorMessages.CircularReference);
                return true;
            }
            return false;
        }

        private bool RejectTooDeep(int maxDepth)
        {
            foreach (var id in Candidates)
            {
                if (TargetOf[id] is null || HabitHierarchy.GetDepth(id, parentsById)
                    + HabitHierarchy.GetSubtreeHeight(id, parentsById) <= maxDepth - 1)
                    continue;
                Reject(id, ErrorMessages.MaxDepthReached.Format(maxDepth));
                return true;
            }
            return false;
        }

        private bool RejectFullParent()
        {
            var childCounts = parentsById.Values.OfType<Guid>().CountBy(id => id).ToDictionary();
            foreach (var id in Candidates)
            {
                if (TargetOf[id] is not { } targetId || HabitsById[id].ParentHabitId == targetId
                    || childCounts[targetId] <= AppConstants.MaxSubHabits)
                    continue;
                Reject(id, new AppError(ValidationErrorCodes.SubHabitLimit, ErrorCopy.English(ValidationErrorCodes.SubHabitLimit)));
                return true;
            }
            return false;
        }

        private bool RejectOverLimitPromotion(int maxHabits)
        {
            var rootCount = habits.Count(h => h.ParentHabitId is null && !h.IsCompleted
                && !(Candidates.Contains(h.Id) && TargetOf[h.Id] is not null));
            foreach (var id in Candidates)
            {
                if (TargetOf[id] is not null || !HabitLiveRootEntry.FromPromotion(HabitsById[id], null))
                    continue;
                if (rootCount >= maxHabits)
                {
                    Reject(id, ErrorMessages.HabitLimitReached.Format(maxHabits));
                    return true;
                }
                rootCount++;
            }
            return false;
        }

        private void Reject(Guid id, AppError error)
        {
            Candidates.Remove(id);
            Errors[id] = error;
            parentsById[id] = HabitsById[id].ParentHabitId;
        }
    }
}
