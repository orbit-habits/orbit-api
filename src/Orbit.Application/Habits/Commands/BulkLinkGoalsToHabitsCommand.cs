using MediatR;
using Microsoft.EntityFrameworkCore;
using Orbit.Application.Common;
using Orbit.Application.Goals.Services;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Habits.Commands;

public record BulkLinkGoalsItem(Guid HabitId, IReadOnlyList<Guid> GoalIds) : IBulkHabitItem;

public record BulkLinkGoalsToHabitsCommand(
    Guid UserId,
    IReadOnlyList<BulkLinkGoalsItem> Items) : IRequest<Result<BulkLinkGoalsResult>>, IBulkHabitCommand<BulkLinkGoalsItem>;

public record BulkLinkGoalsResult(IReadOnlyList<BulkLinkGoalsItemResult> Results);

public record BulkLinkGoalsItemResult(
    int Index,
    BulkItemStatus Status,
    Guid HabitId,
    string? Error = null,
    string? ErrorCode = null) : IBulkItemResult;

/// <summary>
/// Replaces the goal links of many habits, each with its own goal list, with one load of the habits, one load of the goals
/// and one derived goal sync. A goal that the user does not own, or a list over the goal limit, fails only its own item.
/// </summary>
public class BulkLinkGoalsToHabitsCommandHandler(
    IGenericRepository<Habit> habitRepository,
    IGenericRepository<Goal> goalRepository,
    IGoalCompletionService goalCompletionService,
    IUserDateService userDateService) : IRequestHandler<BulkLinkGoalsToHabitsCommand, Result<BulkLinkGoalsResult>>
{
    public async Task<Result<BulkLinkGoalsResult>> Handle(BulkLinkGoalsToHabitsCommand request, CancellationToken cancellationToken)
    {
        var ids = request.Items.Select(item => item.HabitId).Distinct().ToList();
        var habits = (await habitRepository.FindTrackedAsync(
            habit => ids.Contains(habit.Id) && habit.UserId == request.UserId,
            query => query.Include(habit => habit.Goals), cancellationToken)).ToDictionary(habit => habit.Id);
        var goalIds = habits.Values.SelectMany(habit => habit.Goals.Select(goal => goal.Id))
            .Concat(request.Items.SelectMany(item => item.GoalIds)).ToHashSet();
        var goals = (await goalRepository.FindTrackedAsync(
            goal => goalIds.Contains(goal.Id) && goal.UserId == request.UserId,
            query => query.Include(goal => goal.Habits).ThenInclude(habit => habit.Logs), cancellationToken)).ToList();

        var results = new List<BulkLinkGoalsItemResult>();
        var affected = new HashSet<Guid>();
        for (var index = 0; index < request.Items.Count; index++)
        {
            var item = request.Items[index];
            if (!habits.TryGetValue(item.HabitId, out var habit))
            {
                results.Add(Failed(index, item, ErrorMessages.HabitNotFound.Message, ErrorMessages.HabitNotFound.Code));
                continue;
            }
            var requested = goals.Where(goal => item.GoalIds.Contains(goal.Id)).ToList();
            if (item.GoalIds.Distinct().Count() > AppConstants.MaxGoalsPerHabit)
            {
                results.Add(Failed(index, item, $"Link up to {AppConstants.MaxGoalsPerHabit} goals to this habit.", ValidationErrorCodes.HabitGoalLimit));
                continue;
            }
            var resolved = OwnershipValidation.AllResolved(item.GoalIds, requested, goal => goal.Id, ErrorMessages.GoalNotFound);
            if (resolved.IsFailure)
            {
                results.Add(Failed(index, item, resolved.Error, resolved.ErrorCode));
                continue;
            }
            foreach (var goalId in habit.Goals.Select(goal => goal.Id).Concat(item.GoalIds))
                affected.Add(goalId);
            foreach (var existing in habit.Goals.ToList())
                habit.RemoveGoal(existing);
            foreach (var goal in requested)
                habit.AddGoal(goal);
            results.Add(new(index, BulkItemStatus.Success, item.HabitId));
        }

        if (results.Any(result => result.Status == BulkItemStatus.Success))
        {
            var today = await userDateService.GetUserTodayAsync(request.UserId, cancellationToken);
            await goalCompletionService.SyncDerivedGoalsAsync(request.UserId, affected, today, cancellationToken: cancellationToken);
        }
        return Result.Success(new BulkLinkGoalsResult(results));
    }

    private static BulkLinkGoalsItemResult Failed(int index, BulkLinkGoalsItem item, string? error, string? code) =>
        new(index, BulkItemStatus.Failed, item.HabitId, error, code);
}
