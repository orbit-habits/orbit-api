using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Orbit.Application.Common;
using Orbit.Application.Goals.Services;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Goals.Commands;

public record BulkGoalCreateItem(
    string Title,
    string? Description,
    decimal TargetValue,
    string Unit,
    DateOnly? Deadline = null,
    GoalType Type = GoalType.Standard,
    IReadOnlyList<Guid>? HabitIds = null);

public record BulkCreateGoalsCommand(
    Guid UserId,
    IReadOnlyList<BulkGoalCreateItem> Items) : IRequest<Result<BulkGoalsResult>>, IIdempotentCommand, IIdempotencyFingerprint
{
    public string IdempotencyFingerprint => BulkItemsFingerprint.Of(Items);
}

public partial class BulkCreateGoalsCommandHandler(
    IGenericRepository<Goal> goalRepository,
    IGenericRepository<Habit> habitRepository,
    IUserDateService userDateService,
    IGamificationService gamificationService,
    IGoalCompletionService goalCompletionService,
    IUnitOfWork unitOfWork,
    IMemoryCache cache,
    ILogger<BulkCreateGoalsCommandHandler> logger) : IRequestHandler<BulkCreateGoalsCommand, Result<BulkGoalsResult>>
{
    public async Task<Result<BulkGoalsResult>> Handle(BulkCreateGoalsCommand request, CancellationToken cancellationToken)
    {
        var today = await userDateService.GetUserTodayAsync(request.UserId, cancellationToken);
        var logCutoff = HabitMetricsCalculator.GetStreakLogCutoff(today);
        var habitIds = request.Items.SelectMany(item => item.HabitIds ?? []).Distinct().ToList();
        var habits = habitIds.Count == 0
            ? new Dictionary<Guid, Habit>()
            : (await habitRepository.FindTrackedAsync(
                h => habitIds.Contains(h.Id) && h.UserId == request.UserId,
                q => q.Include(h => h.Logs.Where(log => log.Date >= logCutoff)),
                cancellationToken)).ToDictionary(h => h.Id);

        var nextPosition = await GoalPositions.NextAsync(goalRepository, request.UserId, cancellationToken);
        var results = new List<BulkGoalItemResult>(request.Items.Count);
        var linkedGoalIds = new List<Guid>();
        var createdCount = 0;
        for (var index = 0; index < request.Items.Count; index++)
        {
            var built = Build(request.UserId, request.Items[index], today, habits, nextPosition + createdCount);
            if (built.IsFailure)
            {
                results.Add(BulkGoalItemResult.Rejected(index, null, built.Error));
                continue;
            }

            await goalRepository.AddAsync(built.Value, cancellationToken);
            createdCount++;
            if (request.Items[index].HabitIds is { Count: > 0 })
                linkedGoalIds.Add(built.Value.Id);
            results.Add(BulkGoalItemResult.Ok(index, built.Value.Id));
        }

        if (createdCount == 0)
            return Result.Success(new BulkGoalsResult(results));

        if (linkedGoalIds.Count > 0)
            await goalCompletionService.SyncDerivedGoalsAsync(request.UserId, linkedGoalIds, today, cancellationToken: cancellationToken);
        else
            await unitOfWork.SaveChangesAsync(cancellationToken);

        await BestEffortEffect.RunAsync(unitOfWork,
            ct => gamificationService.ProcessGoalCreated(request.UserId, ct, createdCount),
            exception => LogGamificationGoalCreationFailed(logger, exception, request.UserId), cancellationToken);

        await CacheInvalidationHelper.InvalidateUserAiCachesAsync(cache, request.UserId, today);

        return Result.Success(new BulkGoalsResult(results));
    }

    private static Result<Goal> Build(Guid userId, BulkGoalCreateItem item, DateOnly today, IReadOnlyDictionary<Guid, Habit> habits, int position)
    {
        if (item.Deadline is { } deadline && deadline < today)
            return Result.Failure<Goal>(ErrorMessages.DeadlineInPast);

        var linkedIds = item.HabitIds?.Distinct().ToList() ?? [];
        if (linkedIds.Count > AppConstants.MaxHabitsPerGoal)
            return Result.Failure<Goal>(ErrorMessages.MaxHabitsPerGoal.Format(AppConstants.MaxHabitsPerGoal));
        if (linkedIds.Any(id => !habits.ContainsKey(id)))
            return Result.Failure<Goal>(ErrorMessages.HabitNotFound);

        var created = Goal.Create(new Goal.CreateGoalParams(
            userId, item.Title, item.TargetValue, item.Unit, item.Description, item.Deadline, position, item.Type));
        if (created.IsFailure)
            return created;

        foreach (var id in linkedIds)
            created.Value.AddHabit(habits[id]);
        return created;
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "Gamification processing failed for bulk goal creation by user {UserId}")]
    private static partial void LogGamificationGoalCreationFailed(ILogger logger, Exception ex, Guid userId);
}
