using MediatR;
using Microsoft.Extensions.Caching.Memory;
using Orbit.Application.Behaviors;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Goals.Commands;

public record BulkDeleteGoalsCommand(
    Guid UserId,
    IReadOnlyList<Guid> GoalIds) : IRequest<Result<BulkGoalsResult>>, IConcurrencyRetryable;

public class BulkDeleteGoalsCommandHandler(
    IGenericRepository<Goal> goalRepository,
    IUnitOfWork unitOfWork,
    IUserDateService userDateService,
    IMemoryCache cache) : IRequestHandler<BulkDeleteGoalsCommand, Result<BulkGoalsResult>>
{
    public async Task<Result<BulkGoalsResult>> Handle(BulkDeleteGoalsCommand request, CancellationToken cancellationToken)
    {
        var ids = request.GoalIds.Distinct().ToList();
        var goals = (await goalRepository.FindTrackedAsync(
            g => ids.Contains(g.Id) && g.UserId == request.UserId,
            cancellationToken)).ToDictionary(g => g.Id);

        var results = new List<BulkGoalItemResult>(request.GoalIds.Count);
        for (var index = 0; index < request.GoalIds.Count; index++)
        {
            var goalId = request.GoalIds[index];
            if (!goals.TryGetValue(goalId, out var goal))
            {
                results.Add(BulkGoalItemResult.Missing(index, goalId));
                continue;
            }

            goal.SoftDelete();
            results.Add(BulkGoalItemResult.Ok(index, goalId));
        }

        if (goals.Count > 0)
            await unitOfWork.SaveChangesAsync(cancellationToken);

        var today = await userDateService.GetUserTodayAsync(request.UserId, cancellationToken);
        await CacheInvalidationHelper.InvalidateUserAiCachesAsync(cache, request.UserId, today);

        return Result.Success(new BulkGoalsResult(results));
    }
}
