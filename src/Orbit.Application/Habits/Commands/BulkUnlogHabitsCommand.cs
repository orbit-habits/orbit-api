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

public record BulkUnlogItem(Guid HabitId, DateOnly? Date = null) : IBulkHabitItem;

public record BulkUnlogHabitsCommand(
    Guid UserId,
    IReadOnlyList<BulkUnlogItem> Items) : IRequest<Result<BulkUnlogResult>>, IBulkHabitCommand<BulkUnlogItem>, IIdempotentCommand, IIdempotencyFingerprint
{
    public string IdempotencyFingerprint => BulkHabitCommandFingerprint.Create(Items, item => item.Date);
}

public record BulkUnlogResult(IReadOnlyList<BulkUnlogItemResult> Results);

public record BulkUnlogItemResult(
    int Index,
    BulkItemStatus Status,
    Guid HabitId,
    string? Error = null,
    string? ErrorCode = null) : IBulkItemResult;

/// <summary>
/// Undoes the completion of many habits with one load of the habits, one pay gate call, one goal sync and one streak
/// recalculation. Each item uses the rules of the single unlog: its own date, or the latest completion of a completed General task.
/// </summary>
public class BulkUnlogHabitsCommandHandler(
    IGenericRepository<Habit> habitRepository,
    IGenericRepository<HabitLog> habitLogRepository,
    IUserDateService userDateService,
    IPayGateService payGate,
    IUserStreakService userStreakService,
    IGoalCompletionService goalCompletionService,
    IUnitOfWork unitOfWork,
    IMemoryCache cache) : IRequestHandler<BulkUnlogHabitsCommand, Result<BulkUnlogResult>>
{
    public async Task<Result<BulkUnlogResult>> Handle(BulkUnlogHabitsCommand request, CancellationToken cancellationToken)
    {
        var today = await userDateService.GetUserTodayAsync(request.UserId, cancellationToken);
        var outcome = await HabitCeilingLock.ExecuteAsync(
            unitOfWork, request.UserId, token => UnlogAsync(request, today, token), cancellationToken);
        if (outcome.IsSuccess && outcome.Value.Results.Any(item => item.Status == BulkItemStatus.Success))
            await CacheInvalidationHelper.InvalidateUserAiCachesAsync(cache, request.UserId, today, preserveDailyNarrative: true);
        return outcome;
    }

    private async Task<Result<BulkUnlogResult>> UnlogAsync(
        BulkUnlogHabitsCommand request, DateOnly today, CancellationToken cancellationToken)
    {
        var habitIds = request.Items.Select(item => item.HabitId).Distinct().ToList();
        var dates = request.Items.Select(item => item.Date ?? today).Distinct().ToList();
        var loaded = await habitRepository.FindTrackedAsync(
            habit => habitIds.Contains(habit.Id) && habit.UserId == request.UserId,
            query => query.Include(habit => habit.Goals)
                .Include(habit => habit.Logs.Where(log => dates.Contains(log.Date))).AsSplitQuery(),
            cancellationToken);
        var completedGeneralIds = loaded.Where(habit => habit is { Schedule: HabitSchedule.General, IsCompleted: true })
            .Select(habit => habit.Id).ToList();
        if (completedGeneralIds.Count > 0)
            await habitLogRepository.FindTrackedAsync(log => completedGeneralIds.Contains(log.HabitId), cancellationToken);
        var habits = loaded.ToDictionary(habit => habit.Id);

        var results = new BulkUnlogItemResult?[request.Items.Count];
        var pending = new List<(int Index, Habit Habit, HabitLog Completion)>();
        for (var index = 0; index < request.Items.Count; index++)
        {
            var item = request.Items[index];
            if (!habits.TryGetValue(item.HabitId, out var habit))
                results[index] = Failed(index, item, Result.Failure(ErrorMessages.HabitNotFound));
            else if (LogHabitCommandHandler.ValidateDateWindow(habit, item.Date ?? today, today) is { IsFailure: true } window)
                results[index] = Failed(index, item, window);
            else if (HabitCompletionLogResolver.Resolve(habit, item.Date ?? today) is not { } completion)
                results[index] = Failed(index, item, Result.Failure(DomainErrors.LogNotFoundForDate));
            else
                pending.Add((index, habit, completion));
        }

        await HabitHierarchy.LeaveParentsOfTheOtherKindAsync(
            pending.Select(entry => entry.Habit).Where(habit => habit.IsCompleted).Distinct().ToList(),
            request.UserId, habitRepository, cancellationToken);
        var entering = pending.Where(entry => HabitLiveRootEntry.FromUnlog(entry.Habit)).Select(entry => entry.Habit.Id).Distinct().Count();
        if (entering > 0)
        {
            var allowance = await payGate.CanCreateHabits(request.UserId, entering, cancellationToken);
            if (allowance.IsFailure)
                return allowance.PropagateError<BulkUnlogResult>();
        }

        var weekStartDay = await userDateService.GetUserWeekStartDayAsync(request.UserId, cancellationToken);
        foreach (var (index, habit, completion) in pending)
        {
            var item = request.Items[index];
            var unlogged = habit.Unlog(completion.Date, completion.Id, weekStartDay);
            if (unlogged.IsSuccess && habit is { IsBadHabit: true, ParentHabitId: not null })
                unlogged = (await BadHabitParentSlipService.RemoveIfIncompleteAsync(
                    habit, completion.Date, habitRepository, cancellationToken)).IsSuccess
                    ? unlogged : Result.Failure<HabitLog>(DomainErrors.LogNotFoundForDate);
            results[index] = unlogged.IsSuccess
                ? new BulkUnlogItemResult(index, BulkItemStatus.Success, item.HabitId)
                : Failed(index, item, unlogged);
        }

        var changed = results.Where(result => result!.Status == BulkItemStatus.Success)
            .Select(result => habits[result!.HabitId]).DistinctBy(habit => habit.Id).ToList();
        if (changed.Count > 0)
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
            await goalCompletionService.SyncDerivedGoalsAsync(request.UserId,
                changed.SelectMany(habit => habit.Goals).Select(goal => goal.Id).Distinct().ToList(), today,
                cancellationToken: cancellationToken);
            await userStreakService.RecalculateAsync(request.UserId, awardFreezeIfEligible: false, cancellationToken: cancellationToken);
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }

        return Result.Success(new BulkUnlogResult(results!));
    }

    private static BulkUnlogItemResult Failed(int index, BulkUnlogItem item, Result failure) =>
        new(index, BulkItemStatus.Failed, item.HabitId, failure.Error, failure.ErrorCode);
}
