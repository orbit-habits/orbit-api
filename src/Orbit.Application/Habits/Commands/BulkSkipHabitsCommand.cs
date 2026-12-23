using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Orbit.Application.Common;
using Orbit.Application.Habits.Services;
using Orbit.Application.Notifications;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Habits.Commands;

/// <param name="HabitId">The habit to skip.</param>
/// <param name="Date">The day to skip. Today when it is absent.</param>
/// <param name="SkipId">The id that a later undo sends. With no id, the skip of the item has no undo.</param>
/// <param name="ToDate">The day after today to send the next occurrence to, one time. The pattern of the habit stays.
/// With no day, the habit goes to its next occurrence.</param>
public record BulkSkipItem(Guid HabitId, DateOnly? Date = null, Guid? SkipId = null, DateOnly? ToDate = null) : IBulkHabitItem;

public record BulkSkipHabitsCommand(
    Guid UserId,
    IReadOnlyList<BulkSkipItem> Items) : IRequest<Result<BulkSkipResult>>, IBulkHabitCommand<BulkSkipItem>, IIdempotentCommand, IIdempotencyFingerprint
{
    public string IdempotencyFingerprint => BulkHabitCommandFingerprint.Create(Items, item => item.Date)
        + (Items.Any(item => item.SkipId.HasValue) ? $"|{string.Join(';', Items.Select(item => item.SkipId?.ToString("N")))}" : "")
        + (Items.Any(item => item.ToDate.HasValue)
            ? $"|to:{string.Join(';', Items.Select(item => item.ToDate?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)))}"
            : "");
}

public record BulkSkipResult(IReadOnlyList<BulkSkipItemResult> Results);

public record BulkSkipItemResult(
    int Index,
    BulkItemStatus Status,
    Guid HabitId,
    string? Error = null,
    string? ErrorCode = null);

public class BulkSkipHabitsCommandHandler(
    IGenericRepository<Habit> habitRepository,
    IGenericRepository<HabitLog> habitLogRepository,
    IUserDateService userDateService,
    IUnitOfWork unitOfWork,
    IMemoryCache cache,
    IGenericRepository<Notification> notifications,
    IGenericRepository<HabitSkipUndo> skipUndos) : IRequestHandler<BulkSkipHabitsCommand, Result<BulkSkipResult>>
{
    public async Task<Result<BulkSkipResult>> Handle(BulkSkipHabitsCommand request, CancellationToken cancellationToken)
    {
        var today = await userDateService.GetUserTodayAsync(request.UserId, cancellationToken);
        var weekStartDay = await userDateService.GetUserWeekStartDayAsync(request.UserId, cancellationToken);
        var results = new List<BulkSkipItemResult>();
        var receipts = new BulkSkipReceipts(skipUndos, habitLogRepository, request.UserId);

        /** A skip advances a due date or writes a skip log, both inputs a streak repair reads. */
        var refreshed = await HabitCeilingLock.ExecuteAsync(unitOfWork, request.UserId, async ct =>
        {
            var ids = request.Items.Select(item => item.HabitId).ToArray();
            var needsRefresh = habitRepository is not ITrackedEntityLookup<Habit> tracked || tracked.HasTrackedEntities(ids);
            var habitMap = await BulkHabitLoader.LoadHabitsWithRecentLogsAsync(
                habitRepository, habitLogRepository, ids, request.UserId, today, weekStartDay, ct,
                includeGoals: false, includeUndoLinks: request.Items.Any(item => item.SkipId.HasValue));
            if (needsRefresh && !await habitRepository.TryRefreshRangeAsync(habitMap.Values.ToArray(), ct)) return false;
            var dueDateResolution = await HabitDueDateResolutionLoader.LoadAsync(request.UserId,
                habitLogRepository, habitMap.Values, today.AddDays(-AppConstants.DefaultOverdueWindowDays), ct);

            await receipts.LoadAsync(request.Items, ct);

            for (int i = 0; i < request.Items.Count; i++)
            {
                var item = request.Items[i];
                var targetDate = item.Date ?? today;

                try
                {
                    if (receipts.Repeat(item) is { } repeat)
                    {
                        results.Add(new BulkSkipItemResult(i, repeat.IsSuccess ? BulkItemStatus.Success : BulkItemStatus.Failed,
                            item.HabitId, repeat.IsSuccess ? null : repeat.Error, repeat.IsSuccess ? null : repeat.ErrorCode));
                        continue;
                    }

                    var pending = BulkSkipReceipts.Before(item, habitMap.GetValueOrDefault(item.HabitId));
                    var result = item.ToDate is { } toDate
                        ? ProcessMoveItem(i, item.HabitId, toDate, today, weekStartDay, habitMap)
                        : await ProcessSkipItem(
                            i,
                            item.HabitId,
                            targetDate,
                            today,
                            weekStartDay,
                            habitMap,
                            dueDateResolution,
                            ct);
                    if (result.Status == BulkItemStatus.Success)
                        receipts.Keep(pending);
                    results.Add(result);
                }
                catch (Exception)
                {
                    results.Add(new BulkSkipItemResult(
                        Index: i,
                        Status: BulkItemStatus.Failed,
                        HabitId: item.HabitId,
                        Error: ErrorMessages.MutationFailed.Message,
                        ErrorCode: ErrorMessages.MutationFailed.Code));
                }
            }

            await HabitReminderInbox.MarkReadBatchAsync(notifications, request.UserId,
                results.Where(r => r.Status == BulkItemStatus.Success && habitMap.ContainsKey(r.HabitId)).Select(result => (
                    result.HabitId, habitMap[result.HabitId].Schedule is HabitSchedule.OneTime or HabitSchedule.General
                        ? today : request.Items[result.Index].Date ?? today)), ct);
            if (results.Any(result => result.Status == BulkItemStatus.Success))
            {
                await unitOfWork.SaveChangesAsync(ct);
                await receipts.SaveAsync(unitOfWork, ct);
            }
            return true;
        }, cancellationToken);

        if (!refreshed)
            return Result.Failure<BulkSkipResult>(ErrorMessages.ConcurrentUpdateConflict);

        if (results.Any(result => result.Status == BulkItemStatus.Success))
            await CacheInvalidationHelper.InvalidateUserAiCachesAsync(cache, request.UserId, today, preserveDailyNarrative: true);

        return Result.Success(new BulkSkipResult(results));
    }

    internal static async Task<Result> CheckArgumentsAsync(BulkSkipHabitsCommand request,
        IGenericRepository<Habit> habits, IGenericRepository<HabitLog> logs, IUserDateService dates, CancellationToken ct)
    {
        var today = await dates.GetUserTodayAsync(request.UserId, ct);
        var weekStart = await dates.GetUserWeekStartDayAsync(request.UserId, ct);
        var ids = request.Items.Select(item => item.HabitId).ToList();
        var selected = await habits.FindAsync(h => h.UserId == request.UserId && ids.Contains(h.Id), q => q.Include(h => h.Logs), ct);
        var ownership = OwnershipValidation.AllResolved(ids, selected, h => h.Id, ErrorMessages.HabitNotFound);
        if (ownership.IsFailure)
            return ownership;
        var resolution = await HabitDueDateResolutionLoader.LoadAsync(request.UserId, logs, selected, today.AddDays(-AppConstants.MaxReadRangeDays), ct);
        var byId = selected.ToDictionary(h => h.Id);
        Result? generalRejection = null;
        var hasEligibleItem = false;
        foreach (var item in request.Items)
        {
            var result = item.ToDate is { } toDate
                ? SkipHabitArgumentChecks.CheckMove(byId[item.HabitId], toDate, today)
                : SkipHabitArgumentChecks.Check(byId[item.HabitId], item.Date ?? today, today, weekStart,
                    allowOverdue: true, resolution.Contains(item.HabitId), enforceWindow: true);
            if (result.ErrorCode == DomainErrors.CannotSkipGeneralHabit.Code)
                generalRejection = result;
            else if (result.IsFailure)
                return result;
            else
                hasEligibleItem = true;
        }
        return hasEligibleItem ? Result.Success() : generalRejection ?? Result.Success();
    }

    private static BulkSkipItemResult ProcessMoveItem(
        int index, Guid habitId, DateOnly toDate, DateOnly today, int weekStartDay, Dictionary<Guid, Habit> habitMap)
    {
        if (!habitMap.TryGetValue(habitId, out var habit))
            return new BulkSkipItemResult(Index: index, Status: BulkItemStatus.Failed, HabitId: habitId,
                Error: ErrorMessages.HabitNotFound.Message, ErrorCode: ErrorMessages.HabitNotFound.Code);

        var check = SkipHabitArgumentChecks.CheckMove(habit, toDate, today);
        var moved = check.IsSuccess ? habit.MoveOccurrenceTo(toDate, weekStartDay) : check;
        return moved.IsSuccess
            ? new BulkSkipItemResult(Index: index, Status: BulkItemStatus.Success, HabitId: habitId)
            : new BulkSkipItemResult(Index: index, Status: BulkItemStatus.Failed, HabitId: habitId,
                Error: moved.Error, ErrorCode: moved.ErrorCode);
    }

    private async Task<BulkSkipItemResult> ProcessSkipItem(
        int index, Guid habitId, DateOnly targetDate, DateOnly today, int weekStartDay,
        Dictionary<Guid, Habit> habitMap,
        IReadOnlySet<Guid> dueDateResolution,
        CancellationToken cancellationToken)
    {
        if (!habitMap.TryGetValue(habitId, out var habit))
            return new BulkSkipItemResult(Index: index, Status: BulkItemStatus.Failed, HabitId: habitId,
                Error: ErrorMessages.HabitNotFound.Message, ErrorCode: ErrorMessages.HabitNotFound.Code);

        var eligibility = habit.CheckSkipEligibility();
        if (eligibility.IsFailure)
            return new BulkSkipItemResult(Index: index, Status: BulkItemStatus.Failed, HabitId: habitId,
                Error: eligibility.Error, ErrorCode: eligibility.ErrorCode);

        if (targetDate > today)
            return new BulkSkipItemResult(Index: index, Status: BulkItemStatus.Failed, HabitId: habitId,
                Error: ErrorMessages.CannotSkipFutureDate.Message, ErrorCode: ErrorMessages.CannotSkipFutureDate.Code);

        if (targetDate < today.AddDays(-AppConstants.DefaultOverdueWindowDays))
            return new BulkSkipItemResult(Index: index, Status: BulkItemStatus.Failed, HabitId: habitId,
                Error: ErrorMessages.BeyondOverdueWindow.Message, ErrorCode: ErrorMessages.BeyondOverdueWindow.Code);

        if (habit.IsCompleted)
            return new BulkSkipItemResult(Index: index, Status: BulkItemStatus.Failed, HabitId: habitId,
                Error: ErrorMessages.CannotSkipCompletedHabit.Message, ErrorCode: ErrorMessages.CannotSkipCompletedHabit.Code);

        if (habit.Schedule == HabitSchedule.OneTime)
        {
            habit.PostponeTo(today.AddDays(1));
            return new BulkSkipItemResult(Index: index, Status: BulkItemStatus.Success, HabitId: habitId);
        }

        if (habit.Schedule != HabitSchedule.Flexible && habit.NextDueDate > targetDate
            && !(habit.MovedOccurrenceDate <= targetDate))
            return new BulkSkipItemResult(Index: index, Status: BulkItemStatus.Failed, HabitId: habitId,
                Error: ErrorMessages.HabitNotYetDue.Message, ErrorCode: ErrorMessages.HabitNotYetDue.Code);

        if (!HabitScheduleService.IsHabitDueOnDate(habit, targetDate, weekStartDay))
        {
            var isOverdue = habit.Schedule != HabitSchedule.Flexible
                && targetDate == today
                && HabitScheduleService.HasMissedPastOccurrence(
                    habit,
                    today,
                    weekStartDay,
                    dueDateResolution.Contains(habit.Id));
            if (!isOverdue)
                return new BulkSkipItemResult(Index: index, Status: BulkItemStatus.Failed, HabitId: habitId,
                    Error: ErrorMessages.NotScheduledOnDate.Message, ErrorCode: ErrorMessages.NotScheduledOnDate.Code);
        }

        if (habit.Schedule == HabitSchedule.Flexible)
            return await SkipFlexibleAsync(index, habitId, habit, targetDate, weekStartDay, cancellationToken);

        habit.AdvanceDueDate(targetDate, weekStartDay);
        return new BulkSkipItemResult(Index: index, Status: BulkItemStatus.Success, HabitId: habitId);
    }

    private async Task<BulkSkipItemResult> SkipFlexibleAsync(
        int index, Guid habitId, Habit habit, DateOnly targetDate, int weekStartDay, CancellationToken cancellationToken)
    {
        var remaining = HabitScheduleService.GetRemainingCompletions(habit, targetDate, habit.Logs, weekStartDay);
        if (remaining <= 0)
            return new BulkSkipItemResult(Index: index, Status: BulkItemStatus.Failed, HabitId: habitId,
                Error: ErrorMessages.AllInstancesDone.Message, ErrorCode: ErrorMessages.AllInstancesDone.Code);

        var skipResult = habit.SkipFlexible(targetDate);
        if (skipResult.IsFailure)
            return new BulkSkipItemResult(Index: index, Status: BulkItemStatus.Failed, HabitId: habitId,
                Error: skipResult.Error, ErrorCode: skipResult.ErrorCode);

        await habitLogRepository.AddAsync(skipResult.Value, cancellationToken);
        return new BulkSkipItemResult(Index: index, Status: BulkItemStatus.Success, HabitId: habitId);
    }
}
