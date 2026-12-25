using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Goals.Services;

internal static class GoalPositions
{
    /// <summary>The position after the last goal of the account, so a new goal goes to the end of the list.</summary>
    public static async Task<int> NextAsync(
        IGenericRepository<Goal> goalRepository, Guid userId, CancellationToken cancellationToken)
    {
        var last = await goalRepository.ProjectAsync(
            goal => goal.UserId == userId,
            query => query.OrderByDescending(goal => goal.Position).Select(goal => goal.Position).Take(1),
            cancellationToken);
        return last.Count == 0 ? 0 : last[0] + 1;
    }
}
