using MediatR;
using Microsoft.Extensions.Caching.Memory;
using Orbit.Application.Behaviors;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Goals.Commands;

public record BulkRestoreGoalsCommand(
    Guid UserId,
    IReadOnlyList<Guid> GoalIds) : IRequest<Result<BulkGoalsResult>>, IConcurrencyRetryable;

public class BulkRestoreGoalsCommandHandler(
    IGenericRepository<Goal> goalRepository,
    IUnitOfWork unitOfWork,
    IUserDateService userDateService,
    IMemoryCache cache) : IRequestHandler<BulkRestoreGoalsCommand, Result<BulkGoalsResult>>
{
    public async Task<Result<BulkGoalsResult>> Handle(BulkRestoreGoalsCommand request, CancellationToken cancellationToken)
    {
        var ids = request.GoalIds.Distinct().ToList();
        var goals = (await goalRepository.FindTrackedIgnoringFiltersAsync(
            g => ids.Contains(g.Id) && g.UserId == request.UserId,
            cancellationToken)).ToDictionary(g => g.Id);

        var results = new List<BulkGoalItemResult>(request.GoalIds.Count);
        var restored = 0;
        for (var index = 0; index < request.GoalIds.Count; index++)
        {
            var goalId = request.GoalIds[index];
            if (!goals.TryGetValue(goalId, out var goal) || !goal.IsDeleted)
            {
                results.Add(BulkGoalItemResult.Missing(index, goalId));
                continue;
            }

            goal.Restore();
            restored++;
            results.Add(BulkGoalItemResult.Ok(index, goalId));
        }

        if (restored > 0)
            await unitOfWork.SaveChangesAsync(cancellationToken);

        var today = await userDateService.GetUserTodayAsync(request.UserId, cancellationToken);
        await CacheInvalidationHelper.InvalidateUserAiCachesAsync(cache, request.UserId, today);

        return Result.Success(new BulkGoalsResult(results));
    }
}
