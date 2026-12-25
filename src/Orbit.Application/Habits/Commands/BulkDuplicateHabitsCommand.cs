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

public record BulkDuplicateItem(Guid HabitId) : IBulkHabitItem;

public record BulkDuplicateHabitsCommand(
    Guid UserId,
    IReadOnlyList<BulkDuplicateItem> Items)
    : IRequest<Result<BulkDuplicateResult>>, IBulkHabitCommand<BulkDuplicateItem>, IIdempotentCommand, IIdempotencyFingerprint
{
    public string IdempotencyFingerprint => BulkHabitCommandFingerprint.Create(Items, _ => null);
}

public record BulkDuplicateResult(IReadOnlyList<BulkDuplicateItemResult> Results);

public record BulkDuplicateItemResult(
    int Index,
    BulkItemStatus Status,
    Guid HabitId,
    Guid? NewHabitId = null,
    string? Error = null,
    string? ErrorCode = null) : IBulkItemResult;

/// <summary>
/// Duplicates many habits with one load of the habits of the user, one pay gate call, one load of the completion logs
/// and one save. Each copy keeps the rules of <see cref="DuplicateHabitCommand"/>: the sub-habits, the tags, the goals, the
/// switches and the completed state of the one-time and General habits.
/// </summary>
public class BulkDuplicateHabitsCommandHandler(
    IGenericRepository<Habit> habitRepository,
    IGenericRepository<HabitLog> habitLogRepository,
    IPayGateService payGateService,
    IUnitOfWork unitOfWork,
    IUserDateService userDateService,
    IGoalCompletionService goalCompletionService,
    IMemoryCache cache) : IRequestHandler<BulkDuplicateHabitsCommand, Result<BulkDuplicateResult>>
{
    public Task<Result<BulkDuplicateResult>> Handle(BulkDuplicateHabitsCommand request, CancellationToken cancellationToken) =>
        HabitCeilingLock.ExecuteAsync(unitOfWork, request.UserId, token => DuplicateAsync(request, token), cancellationToken);

    private async Task<Result<BulkDuplicateResult>> DuplicateAsync(BulkDuplicateHabitsCommand request, CancellationToken cancellationToken)
    {
        var branches = await HabitBranch.LoadTrackedAsync(habitRepository, request.UserId,
            request.Items.Select(item => item.HabitId).ToList(), query => query.Include(habit => habit.Tags).Include(habit => habit.Goals), cancellationToken);
        var habitsById = branches.ToDictionary(habit => habit.Id);
        var childLookup = branches.ToLookup(habit => habit.ParentHabitId);

        var today = await userDateService.GetUserTodayAsync(request.UserId, cancellationToken);
        var found = request.Items.Count(item => habitsById.TryGetValue(item.HabitId, out var habit)
            && !DuplicateHabitCommandHandler.HasEnded(habit, today));
        if (found > 0)
        {
            var allowance = await payGateService.CanCreateHabits(request.UserId, found, cancellationToken);
            if (!allowance.IsSuccess)
                return allowance.PropagateError<BulkDuplicateResult>();
        }

        var completedIds = request.Items.Where(item => habitsById.ContainsKey(item.HabitId))
            .SelectMany(item => DuplicateHabitCommandHandler.EnumerateSubtree(habitsById[item.HabitId], childLookup))
            .Where(habit => habit.Schedule is HabitSchedule.OneTime or HabitSchedule.General && habit.IsCompleted)
            .Select(habit => habit.Id).ToHashSet();
        var completionLogs = completedIds.Count == 0
            ? new Dictionary<Guid, HabitLog>()
            : (await habitLogRepository.FindAsync(log => completedIds.Contains(log.HabitId) && log.Value > 0, cancellationToken))
                .GroupBy(log => log.HabitId).ToDictionary(group => group.Key, group => group.OrderByDescending(log => log.Date).First());

        var slipAlerts = await DuplicateHabitCommandHandler.CanCopySlipAlertsAsync(
            payGateService, request.UserId, branches, cancellationToken);
        var context = new DuplicateHabitCommandHandler.CopyContext(completionLogs, slipAlerts);
        var nextPosition = await LoadNextPositionsAsync(request, habitsById, cancellationToken);
        var results = new List<BulkDuplicateItemResult>();
        for (var index = 0; index < request.Items.Count; index++)
        {
            var item = request.Items[index];
            if (!habitsById.TryGetValue(item.HabitId, out var original))
            {
                results.Add(new(index, BulkItemStatus.Failed, item.HabitId, Error: ErrorMessages.HabitNotFound.Message, ErrorCode: ErrorMessages.HabitNotFound.Code));
                continue;
            }
            if (DuplicateHabitCommandHandler.HasEnded(original, today))
            {
                results.Add(new(index, BulkItemStatus.Failed, item.HabitId, Error: ErrorMessages.HabitEnded.Message, ErrorCode: ErrorMessages.HabitEnded.Code));
                continue;
            }
            var position = nextPosition[original.ParentHabitId ?? Guid.Empty];
            var copy = DuplicateHabitCommandHandler.CloneHabit(original, original.ParentHabitId, position, context);
            if (copy.IsFailure)
            {
                results.Add(new(index, BulkItemStatus.Failed, item.HabitId, Error: copy.Error, ErrorCode: copy.ErrorCode));
                continue;
            }
            nextPosition[original.ParentHabitId ?? Guid.Empty] = position + 1;
            await habitRepository.AddAsync(copy.Value, cancellationToken);
            context.LinkGoals(original, copy.Value);
            await DuplicateHabitCommandHandler.DuplicateChildren(
                original.Id, copy.Value.Id, childLookup, context, habitRepository, cancellationToken);
            results.Add(new(index, BulkItemStatus.Success, item.HabitId, copy.Value.Id));
        }

        if (results.Any(result => result.Status == BulkItemStatus.Success))
        {
            await DuplicateHabitCommandHandler.SaveAsync(
                context, request.UserId, today, goalCompletionService, unitOfWork, cancellationToken);
            await CacheInvalidationHelper.InvalidateUserAiCachesAsync(cache, request.UserId, today);
        }
        return Result.Success(new BulkDuplicateResult(results));
    }

    /// <summary>The position after the last habit of each group that gets a copy. An empty id stands for the top habits.</summary>
    private async Task<Dictionary<Guid, int>> LoadNextPositionsAsync(
        BulkDuplicateHabitsCommand request, Dictionary<Guid, Habit> habitsById, CancellationToken cancellationToken)
    {
        var parentIds = request.Items.Where(item => habitsById.ContainsKey(item.HabitId))
            .Select(item => habitsById[item.HabitId].ParentHabitId).Distinct().ToList();
        var next = parentIds.Exists(id => id is not null)
            ? await HabitBranch.NextPositionsAsync(habitRepository, request.UserId, parentIds.OfType<Guid>().ToList(), cancellationToken)
            : [];
        if (parentIds.Contains(null))
            next[Guid.Empty] = await HabitBranch.NextPositionAsync(habitRepository, request.UserId, null, cancellationToken);
        return next;
    }
}
