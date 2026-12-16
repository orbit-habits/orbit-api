using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Orbit.Application.Common;
using Orbit.Application.Goals.Services;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Habits.Commands;

public record BulkUndoSkipItem(Guid HabitId, Guid SkipId) : IBulkHabitItem;

public record BulkUndoSkipHabitsCommand(
    Guid UserId,
    IReadOnlyList<BulkUndoSkipItem> Items) : IRequest<Result<BulkUndoSkipResult>>, IBulkHabitCommand<BulkUndoSkipItem>, IIdempotentCommand, IIdempotencyFingerprint
{
    public string IdempotencyFingerprint => string.Join(';', Items.Select(item => $"{item.HabitId:N}:{item.SkipId:N}"));
}

public record BulkUndoSkipResult(IReadOnlyList<BulkUndoSkipItemResult> Results);

public record BulkUndoSkipItemResult(
    int Index,
    BulkItemStatus Status,
    Guid HabitId,
    string? Error = null,
    string? ErrorCode = null) : IBulkItemResult;

/// <summary>
/// Undoes the skip of many habits with one load of the skip receipts, the habits and their log states, one pay gate call,
/// one write of the undone schedules and one goal sync. Each item keeps the rules of <see cref="UndoSkipHabitCommand"/>.
/// </summary>
public sealed class BulkUndoSkipHabitsCommandHandler(
    SkipHabitRepositories repos,
    IUserDateService userDateService,
    IGoalCompletionService goalCompletionService,
    IPayGateService payGate,
    IUnitOfWork unitOfWork,
    IHabitSkipUndoWriter undoWriter,
    IMemoryCache cache) : IRequestHandler<BulkUndoSkipHabitsCommand, Result<BulkUndoSkipResult>>
{
    public async Task<Result<BulkUndoSkipResult>> Handle(BulkUndoSkipHabitsCommand request, CancellationToken cancellationToken)
    {
        var outcome = await HabitCeilingLock.ExecuteAsync(
            unitOfWork, request.UserId, token => UndoAsync(request, token), cancellationToken);
        if (outcome.IsSuccess && outcome.Value.Results.Any(item => item.Status == BulkItemStatus.Success))
        {
            var today = await userDateService.GetUserTodayAsync(request.UserId, cancellationToken);
            await CacheInvalidationHelper.InvalidateUserAiCachesAsync(cache, request.UserId, today, preserveDailyNarrative: true);
        }
        return outcome;
    }

    private async Task<Result<BulkUndoSkipResult>> UndoAsync(BulkUndoSkipHabitsCommand request, CancellationToken cancellationToken)
    {
        var skipIds = request.Items.Select(item => item.SkipId).Distinct().ToList();
        var habitIds = request.Items.Select(item => item.HabitId).Distinct().ToList();
        var receipts = (await repos.SkipUndos.FindTrackedAsync(
            skip => skipIds.Contains(skip.Id) && skip.UserId == request.UserId, cancellationToken)).ToDictionary(skip => skip.Id);
        var habits = (await repos.Habits.FindTrackedAsync(
            habit => habitIds.Contains(habit.Id) && habit.UserId == request.UserId,
            query => query.Include(habit => habit.Logs).Include(habit => habit.Goals).Include(habit => habit.Tags).AsSplitQuery(),
            cancellationToken)).ToDictionary(habit => habit.Id);
        var states = await SkipUndoLogState.ReadManyAsync(repos.HabitLogs, habits.Values.ToList(), cancellationToken);

        var results = new BulkUndoSkipItemResult?[request.Items.Count];
        var eligible = new List<(int Index, HabitSkipUndo Receipt, Habit Habit)>();
        var queued = new HashSet<Guid>();
        for (var index = 0; index < request.Items.Count; index++)
        {
            var item = request.Items[index];
            if (!receipts.TryGetValue(item.SkipId, out var receipt) || receipt.HabitId != item.HabitId)
                results[index] = Failed(index, item, Result.Failure(DomainErrors.SkipNotFound));
            else if (receipt.IsUndone)
                results[index] = new BulkUndoSkipItemResult(index, BulkItemStatus.Success, item.HabitId);
            else if (!habits.TryGetValue(item.HabitId, out var habit))
                results[index] = Failed(index, item, Result.Failure(ErrorMessages.HabitNotFound));
            else if (receipt.CheckUndo(habit, states[habit.Id]) is { IsFailure: true } guard)
                results[index] = Failed(index, item, guard);
            else if (!queued.Add(receipt.Id))
                results[index] = new BulkUndoSkipItemResult(index, BulkItemStatus.Success, item.HabitId);
            else
                eligible.Add((index, receipt, habit));
        }

        var entering = eligible.Where(entry => entry.Habit.IsCompleted && !entry.Receipt.PreviousIsCompleted
            && entry.Habit.ParentHabitId is null).Select(entry => entry.Habit.Id).Distinct().Count();
        if (entering > 0)
        {
            var allowance = await payGate.CanCreateHabits(request.UserId, entering, cancellationToken);
            if (allowance.IsFailure)
                return allowance.PropagateError<BulkUndoSkipResult>();
        }

        var writes = new List<(Habit Habit, DateTime ExpectedUpdatedAtUtc)>();
        foreach (var (index, receipt, habit) in eligible)
        {
            var restored = receipt.Undo(habit, states[habit.Id]);
            results[index] = restored.IsSuccess
                ? new BulkUndoSkipItemResult(index, BulkItemStatus.Success, habit.Id)
                : Failed(index, request.Items[index], restored);
            if (restored.IsSuccess)
                writes.Add((habit, receipt.ExpectedUpdatedAtUtc));
        }

        if (writes.Count > 0)
        {
            await undoWriter.SaveManyAsync(writes, cancellationToken);
            await unitOfWork.SaveChangesAsync(cancellationToken);
            var today = await userDateService.GetUserTodayAsync(request.UserId, cancellationToken);
            var streakGoalIds = writes.SelectMany(write => write.Habit.Goals)
                .Where(goal => goal.Type == GoalType.Streak && goal.Status == GoalStatus.Active)
                .Select(goal => goal.Id).Distinct().ToList();
            await goalCompletionService.SyncDerivedGoalsAsync(request.UserId, streakGoalIds, today, cancellationToken: cancellationToken);
        }

        return Result.Success(new BulkUndoSkipResult(results!));
    }

    private static BulkUndoSkipItemResult Failed(int index, BulkUndoSkipItem item, Result failure) =>
        new(index, BulkItemStatus.Failed, item.HabitId, failure.Error, failure.ErrorCode);
}
