using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Orbit.Application.Common;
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
/// and one save. Each copy keeps the rules of <see cref="DuplicateHabitCommand"/>: the sub-habits, the tags and the
/// completed state of the one-time and General habits.
/// </summary>
public class BulkDuplicateHabitsCommandHandler(
    IGenericRepository<Habit> habitRepository,
    IGenericRepository<HabitLog> habitLogRepository,
    IPayGateService payGateService,
    IUnitOfWork unitOfWork,
    IUserDateService userDateService,
    IMemoryCache cache) : IRequestHandler<BulkDuplicateHabitsCommand, Result<BulkDuplicateResult>>
{
    public Task<Result<BulkDuplicateResult>> Handle(BulkDuplicateHabitsCommand request, CancellationToken cancellationToken) =>
        HabitCeilingLock.ExecuteAsync(unitOfWork, request.UserId, token => DuplicateAsync(request, token), cancellationToken);

    private async Task<Result<BulkDuplicateResult>> DuplicateAsync(BulkDuplicateHabitsCommand request, CancellationToken cancellationToken)
    {
        var allHabits = await habitRepository.FindTrackedAsync(
            habit => habit.UserId == request.UserId, query => query.Include(habit => habit.Tags), cancellationToken);
        var habitsById = allHabits.ToDictionary(habit => habit.Id);
        var childLookup = allHabits.ToLookup(habit => habit.ParentHabitId);

        var found = request.Items.Count(item => habitsById.ContainsKey(item.HabitId));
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

        var nextPosition = new Dictionary<Guid, int>();
        var results = new List<BulkDuplicateItemResult>();
        for (var index = 0; index < request.Items.Count; index++)
        {
            var item = request.Items[index];
            if (!habitsById.TryGetValue(item.HabitId, out var original))
            {
                results.Add(new(index, BulkItemStatus.Failed, item.HabitId, Error: ErrorMessages.HabitNotFound.Message, ErrorCode: ErrorMessages.HabitNotFound.Code));
                continue;
            }
            if (!nextPosition.TryGetValue(original.ParentHabitId ?? Guid.Empty, out var position))
                position = allHabits.Where(habit => habit.ParentHabitId == original.ParentHabitId && !habit.IsDeleted)
                    .Select(habit => habit.Position ?? -1).DefaultIfEmpty(-1).Max() + 1;
            var copy = DuplicateHabitCommandHandler.CloneHabit(original, original.ParentHabitId, position, completionLogs);
            if (copy.IsFailure)
            {
                results.Add(new(index, BulkItemStatus.Failed, item.HabitId, Error: copy.Error, ErrorCode: copy.ErrorCode));
                continue;
            }
            nextPosition[original.ParentHabitId ?? Guid.Empty] = position + 1;
            await habitRepository.AddAsync(copy.Value, cancellationToken);
            foreach (var tag in original.Tags)
                copy.Value.AddTag(tag);
            await DuplicateHabitCommandHandler.DuplicateChildren(
                original.Id, copy.Value.Id, childLookup, completionLogs, habitRepository, cancellationToken);
            results.Add(new(index, BulkItemStatus.Success, item.HabitId, copy.Value.Id));
        }

        if (results.Any(result => result.Status == BulkItemStatus.Success))
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
            var today = await userDateService.GetUserTodayAsync(request.UserId, cancellationToken);
            await CacheInvalidationHelper.InvalidateUserAiCachesAsync(cache, request.UserId, today);
        }
        return Result.Success(new BulkDuplicateResult(results));
    }
}
