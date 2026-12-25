using Microsoft.EntityFrameworkCore;
using Orbit.Application.Common;
using Orbit.Application.Goals.Services;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Goals.Queries;

/// <summary>
/// The loaded goal together with the user's "today" used to build it and its projected
/// <see cref="GoalDetailDto"/>. Callers that also need goal metrics reuse <see cref="Goal"/> and
/// <see cref="UserToday"/> rather than reloading.
/// </summary>
internal record GoalDetailResult(Goal Goal, DateOnly UserToday, int WeekStartDay, TimeZoneInfo TimeZone, GoalDetailDto Dto);

/// <summary>
/// Loads a single owner-scoped goal with its progress logs and windowed habit logs, applies the
/// read-time progress sync, and projects the shared <see cref="GoalDetailDto"/>. Returns null when the
/// goal is not found so callers can surface their own typed failure.
/// </summary>
internal static class GoalDetailLoader
{
    public static async Task<GoalDetailResult?> BuildGoalDetailAsync(
        IGenericRepository<Goal> goalRepository,
        IUserDateService userDateService,
        Guid goalId,
        Guid userId,
        CancellationToken cancellationToken,
        bool forMetrics = false)
    {
        var userToday = await userDateService.GetUserTodayAsync(userId, cancellationToken);
        var weekStartDay = await userDateService.GetUserWeekStartDayAsync(userId, cancellationToken);
        var timeZone = await userDateService.GetUserTimeZoneAsync(userId, cancellationToken);
        // ProgressHistory returns every goal progress entry. https://github.com/thomasluizon/orbit-tickets/issues/743
        var goals = await goalRepository.FindAsync(
            g => g.Id == goalId && g.UserId == userId,
            q => q.Include(g => g.ProgressLogs).Include(g => g.Habits),
            cancellationToken);
        var goal = goals.Count > 0 ? goals[0] : null;

        if (goal is null)
            return null;

        if (forMetrics || goal.Type == GoalType.Streak)
            await LoadHabitLogsAsync(goalRepository, goal, userToday, cancellationToken);

        if (goal.Type == GoalType.Standard && goal.HasActiveLinkedHabits && goal.Status == GoalStatus.Active)
        {
            var counts = await GoalStandardCompletionReader.ReadCountsAsync(
                goalRepository, userId, [goal.Id], cancellationToken);
            GoalProgressSyncService.ApplyReadValue(goal, counts.GetValueOrDefault(goal.Id));
        }
        else
        {
            GoalProgressSyncService.ApplyReadValue(goal, userToday, weekStartDay);
        }

        var progressPercentage = goal.TargetValue > 0
            ? Math.Min(100, Math.Round(goal.CurrentValue / goal.TargetValue * 100, 1))
            : 0;

        var progressHistory = goal.ProgressLogs
            .OrderByDescending(l => l.CreatedAtUtc)
            .Select(l => new GoalProgressEntryDto(l.Value, l.PreviousValue, l.Note, l.CreatedAtUtc))
            .ToList();

        var linkedHabits = goal.Habits
            .Select(h => new LinkedHabitDto(h.Id, h.Title))
            .ToList();

        var dto = new GoalDetailDto(
            goal.Id, goal.Title, goal.Description, goal.TargetValue, goal.CurrentValue,
            goal.Unit, goal.Status, goal.Type, goal.Deadline, goal.Position, goal.CreatedAtUtc,
            goal.CompletedAtUtc, progressPercentage, progressHistory, linkedHabits,
            goal.IsProgressDerived);

        return new GoalDetailResult(goal, userToday, weekStartDay, timeZone, dto);
    }

    /// <summary>The streak and the habit rates use the day and the value of a log. A standard goal gets its value from a count.</summary>
    private static async Task LoadHabitLogsAsync(
        IGenericRepository<Goal> goalRepository, Goal goal, DateOnly userToday, CancellationToken cancellationToken)
    {
        var logCutoff = HabitMetricsCalculator.GetStreakLogCutoff(userToday);
        var rows = await goalRepository.ProjectAsync(
            candidate => candidate.Id == goal.Id && candidate.UserId == goal.UserId,
            query => query.SelectMany(candidate => candidate.Habits)
                .SelectMany(habit => habit.Logs.Where(log => !log.IsDeleted && log.Date >= logCutoff))
                .Select(log => new HabitMetricLog(log.HabitId, log.Date, log.Value, log.IsDeleted)),
            cancellationToken);
        var logsByHabit = rows.ToLookup(row => row.HabitId, row => HabitLog.FromSummaryRead(row.HabitId, row.Date, row.Value));
        foreach (var habit in goal.Habits)
            habit.LoadScheduleLogsForRead(logsByHabit[habit.Id]);
    }
}
