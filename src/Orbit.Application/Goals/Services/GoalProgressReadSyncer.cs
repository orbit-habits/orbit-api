using Microsoft.EntityFrameworkCore;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Goals.Services;

public interface IGoalProgressReadSyncer
{
    Task<IReadOnlyDictionary<Guid, int>> ComputeFreshValuesForGoalsAsync(Guid userId, DateOnly userToday,
        IReadOnlyCollection<Guid> goalIds, CancellationToken cancellationToken);
    Task<IReadOnlyDictionary<Guid, int>> ComputeFreshValuesAsync(Guid userId, DateOnly userToday, CancellationToken cancellationToken);
}

public class GoalProgressReadSyncer(
    IGenericRepository<Goal> goalRepository,
    IUserDateService userDateService) : IGoalProgressReadSyncer
{
    public Task<IReadOnlyDictionary<Guid, int>> ComputeFreshValuesAsync(
        Guid userId, DateOnly userToday, CancellationToken cancellationToken) => ComputeAsync(userId, userToday, null, cancellationToken);

    public Task<IReadOnlyDictionary<Guid, int>> ComputeFreshValuesForGoalsAsync(Guid userId, DateOnly userToday,
        IReadOnlyCollection<Guid> goalIds, CancellationToken cancellationToken) =>
        goalIds.Count == 0 ? Task.FromResult<IReadOnlyDictionary<Guid, int>>(new Dictionary<Guid, int>())
            : ComputeAsync(userId, userToday, goalIds, cancellationToken);

    private async Task<IReadOnlyDictionary<Guid, int>> ComputeAsync(Guid userId, DateOnly userToday,
        IReadOnlyCollection<Guid>? requestedGoals, CancellationToken cancellationToken)
    {
        var restrict = requestedGoals is not null;
        var requestedIds = requestedGoals?.ToArray() ?? [];
        var weekStartDay = await userDateService.GetUserWeekStartDayAsync(userId, cancellationToken);
        var candidates = await goalRepository.FindAsync(
            g => g.UserId == userId && (!restrict || requestedIds.Contains(g.Id))
                 && g.Status == GoalStatus.Active
                 && (g.Type == GoalType.Streak || g.Habits.Any()),
            cancellationToken);

        if (candidates.Count == 0)
            return new Dictionary<Guid, int>();

        var freshValues = new Dictionary<Guid, int>();
        var standardIds = candidates.Where(goal => goal.Type == GoalType.Standard)
            .Select(goal => goal.Id).ToList();
        var standardCounts = await GoalStandardCompletionReader.ReadCountsAsync(
            goalRepository, userId, standardIds, cancellationToken);
        foreach (var goalId in standardIds)
            freshValues[goalId] = standardCounts.GetValueOrDefault(goalId);

        var streakIds = candidates.Where(goal => goal.Type == GoalType.Streak)
            .Select(goal => goal.Id).ToHashSet();
        if (streakIds.Count == 0)
            return freshValues;

        var logCutoff = HabitMetricsCalculator.GetStreakLogCutoff(userToday);
        var streakGoals = await goalRepository.FindAsync(
            g => streakIds.Contains(g.Id),
            q => q.Include(g => g.Habits).ThenInclude(h => h.Logs.Where(l => l.Date >= logCutoff)),
            cancellationToken);
        foreach (var goal in streakGoals)
        {
            if (GoalProgressSyncService.ComputeReadValue(goal, userToday, weekStartDay) is { } readValue)
                freshValues[goal.Id] = readValue;
        }

        return freshValues;
    }
}
