using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Orbit.Application.Behaviors;
using Orbit.Application.Common;
using Orbit.Application.Goals.Services;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Habits.Commands;

public record BulkRestoreHabitsCommand(
    Guid UserId,
    IReadOnlyList<Guid> HabitIds) : IRequest<Result<BulkRestoreResult>>, IConcurrencyRetryable;

public record BulkRestoreResult(IReadOnlyList<BulkRestoreItemResult> Results);

public record BulkRestoreItemResult(
    int Index,
    BulkItemStatus Status,
    Guid HabitId,
    string? Error = null,
    string? ErrorCode = null,
    IReadOnlyList<Guid>? CascadedHabitIds = null);

/// <summary>
/// Restores many deleted habits with one load of the deleted habits of the user and one save.
/// Each habit brings back the sub-habits that its delete cascaded, as <see cref="RestoreHabitCommand"/> does.
/// </summary>
public class BulkRestoreHabitsCommandHandler(
    IGenericRepository<Habit> habitRepository,
    IPayGateService payGate,
    IUserStreakService userStreakService,
    IGoalCompletionService goalCompletionService,
    IUnitOfWork unitOfWork,
    IUserDateService userDateService,
    IMemoryCache cache) : IRequestHandler<BulkRestoreHabitsCommand, Result<BulkRestoreResult>>
{
    public async Task<Result<BulkRestoreResult>> Handle(
        BulkRestoreHabitsCommand request, CancellationToken cancellationToken)
    {
        Result<BulkRestoreResult> outcome = Result.Failure<BulkRestoreResult>(ErrorMessages.MutationFailed);
        await HabitCeilingLock.ExecuteAsync(
            unitOfWork, request.UserId, async ct => { outcome = await RestoreAsync(request, ct); }, cancellationToken);
        if (outcome.IsFailure)
            return outcome.PropagateError<BulkRestoreResult>();

        if (outcome.Value.Results.Any(item => item.Status == BulkItemStatus.Success))
        {
            var today = await userDateService.GetUserTodayAsync(request.UserId, cancellationToken);
            await CacheInvalidationHelper.InvalidateUserAiCachesAsync(cache, request.UserId, today);
        }

        return outcome;
    }

    private async Task<Result<BulkRestoreResult>> RestoreAsync(
        BulkRestoreHabitsCommand request, CancellationToken cancellationToken)
    {
        var deleted = await habitRepository.FindTrackedIgnoringFiltersAsync(
            h => h.UserId == request.UserId && h.IsDeleted,
            query => query.Include(h => h.Goals),
            cancellationToken);
        var deletedById = deleted.ToDictionary(h => h.Id);
        var childrenByParentId = deleted
            .Where(h => h.ParentHabitId.HasValue)
            .ToLookup(h => h.ParentHabitId!.Value);

        var results = new List<BulkRestoreItemResult>(request.HabitIds.Count);
        var restored = new Dictionary<Guid, Habit>();
        var restoredRoots = new List<Habit>();
        for (var i = 0; i < request.HabitIds.Count; i++)
        {
            var habitId = request.HabitIds[i];
            if (restored.ContainsKey(habitId))
            {
                results.Add(new BulkRestoreItemResult(i, BulkItemStatus.Success, habitId, CascadedHabitIds: []));
                continue;
            }

            if (!deletedById.TryGetValue(habitId, out var habit))
            {
                results.Add(new BulkRestoreItemResult(i, BulkItemStatus.Failed, habitId,
                    ErrorMessages.HabitNotFound.Message, ErrorMessages.HabitNotFound.Code));
                continue;
            }

            var subtree = SubtreeDeletedWith(habit, childrenByParentId);
            foreach (var member in subtree)
                restored[member.Id] = member;
            if (HabitLiveRootEntry.FromRestore(habit))
                restoredRoots.Add(habit);
            results.Add(new BulkRestoreItemResult(i, BulkItemStatus.Success, habitId,
                CascadedHabitIds: subtree.Where(member => member.Id != habitId).Select(member => member.Id).ToList()));
        }

        if (restored.Count == 0)
            return Result.Success(new BulkRestoreResult(results));

        if (restoredRoots.Count > 0)
        {
            var allowance = await payGate.CanCreateHabits(request.UserId, restoredRoots.Count, cancellationToken);
            if (allowance.IsFailure)
                return allowance.PropagateError<BulkRestoreResult>();
        }

        var goalIds = restored.Values
            .SelectMany(habit => habit.Goals)
            .Where(goal => !goal.IsDeleted && goal.UserId == request.UserId && goal.IsProgressDerived)
            .Select(goal => goal.Id)
            .Distinct()
            .ToList();
        foreach (var habit in restored.Values)
            habit.Restore();

        var today = await userDateService.GetUserTodayAsync(request.UserId, cancellationToken);
        if (goalIds.Count > 0)
        {
            await goalCompletionService.SyncDerivedGoalsAsync(
                request.UserId, goalIds, today, cancellationToken: cancellationToken);
        }
        else
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }

        await ConcurrencyRetry.SaveWithRetryAsync(
            unitOfWork,
            ct => userStreakService.RecalculateAsync(request.UserId, cancellationToken: ct),
            cancellationToken);

        return Result.Success(new BulkRestoreResult(results));
    }

    /// <summary>
    /// The habit and each deleted descendant that carries the same deleted instant. A descendant with
    /// another instant was deleted by an unrelated action, so it stays deleted but the walk goes through it.
    /// </summary>
    private static List<Habit> SubtreeDeletedWith(Habit root, ILookup<Guid, Habit> childrenByParentId)
    {
        var members = new List<Habit> { root };
        var visited = new HashSet<Guid> { root.Id };
        var parents = new List<Guid> { root.Id };
        while (parents.Count > 0)
        {
            var next = new List<Guid>();
            foreach (var child in parents.SelectMany(parentId => childrenByParentId[parentId]))
            {
                if (!visited.Add(child.Id))
                    continue;

                next.Add(child.Id);
                if (child.DeletedAtUtc == root.DeletedAtUtc)
                    members.Add(child);
            }
            parents = next;
        }
        return members;
    }
}
