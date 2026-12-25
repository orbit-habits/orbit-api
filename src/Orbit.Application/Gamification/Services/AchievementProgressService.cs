using Orbit.Application.Common;
using Orbit.Application.Gamification.Models;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Gamification.Services;

public sealed record GoalTotals(int Created, int Completed);

public interface IAchievementProgressService
{
    /// <summary>
    /// Loads the user's current values for every quantifiable achievement metric in a bounded number
    /// of queries independent of the achievement count, expanding the log window for long streaks.
    /// <paramref name="earnedIds"/> skips streak, completion count and time-of-day reads when their achievements are earned.
    /// </summary>
    Task<AchievementProgressMetrics> LoadAsync(User user, IReadOnlySet<string> earnedIds, CancellationToken cancellationToken);
}

public class AchievementProgressService(
    IGenericRepository<Habit> habitRepository,
    IGenericRepository<HabitLog> habitLogRepository,
    IGenericRepository<Goal> goalRepository,
    IUserDateService userDateService) : IAchievementProgressService
{
    private const int InitialStreakWindowDays = 64;

    public async Task<AchievementProgressMetrics> LoadAsync(
        User user, IReadOnlySet<string> earnedIds, CancellationToken cancellationToken)
    {
        var today = await userDateService.GetUserTodayAsync(user.Id, cancellationToken);
        var userTimeZone = TimeZoneHelper.FindTimeZone(user.TimeZone);

        var habits = (await habitRepository.ProjectAsync(
            h => h.UserId == user.Id, HabitScheduleProjection.Select, cancellationToken))
            .Select(snapshot => Habit.FromScheduleSnapshot(snapshot, user.Id))
            .ToList();
        var habitIds = habits.Select(h => h.Id).ToList();
        var goodHabits = habits.Where(h => !h.IsBadHabit).ToList();
        var maxCurrentStreak = await LoadMaxCurrentStreakAsync(
            goodHabits, earnedIds, today, user.WeekStartDay, userTimeZone, cancellationToken);

        var cleanDays = earnedIds.Contains(AchievementDefinitions.BadHabitBreaker) || !habits.Any(h => h.IsBadHabit)
            ? 0
            : (await HabitCleanDays.LoadAsync(habitRepository, user.Id, today, cancellationToken))
                .Values.DefaultIfEmpty().Max();

        var totalCompletionCutoff = today.AddDays(-AppConstants.TotalCompletionWindowDays);
        var totalCompletions = habitIds.Count == 0 || AllEarned(ProgressMetric.TotalCompletions, earnedIds)
            ? 0
            : await habitLogRepository.CountAsync(
                l => habitIds.Contains(l.HabitId) && l.Value > 0 && l.Date >= totalCompletionCutoff, cancellationToken);

        var goals = (await goalRepository.ProjectAsync(
            goal => goal.UserId == user.Id,
            query => query.GroupBy(goal => goal.UserId).Select(group => new GoalTotals(
                group.Count(), group.Count(goal => goal.Status == GoalStatus.Completed))),
            cancellationToken)).SingleOrDefault(new GoalTotals(0, 0));

        var (earlyLogs, nightLogs) = await CountTimeOfDayLogsAsync(
            habitIds, earnedIds, userTimeZone, cancellationToken);

        return new AchievementProgressMetrics(
            maxCurrentStreak,
            totalCompletions,
            goals.Created,
            goals.Completed,
            earlyLogs,
            nightLogs,
            cleanDays);
    }

    private static bool AllEarned(ProgressMetric metric, IReadOnlySet<string> earnedIds) =>
        AchievementDefinitions.All.Where(definition => definition.Metric == metric)
            .All(definition => earnedIds.Contains(definition.Id));

    private async Task<int> LoadMaxCurrentStreakAsync(
        IReadOnlyList<Habit> goodHabits, IReadOnlySet<string> earnedIds, DateOnly today,
        int weekStartDay, TimeZoneInfo userTimeZone, CancellationToken cancellationToken)
    {
        if (goodHabits.Count == 0 || AllEarned(ProgressMetric.CurrentStreak, earnedIds))
            return 0;

        var pendingHabits = goodHabits.ToList();
        var logsByHabit = goodHabits.ToDictionary(habit => habit.Id, _ => new List<HabitMetricLog>());
        var windowDays = InitialStreakWindowDays;
        DateOnly? previousCutoff = null;
        var maxCurrentStreak = 0;

        while (pendingHabits.Count > 0)
        {
            var cutoff = today.AddDays(-windowDays);
            var pendingIds = pendingHabits.Select(habit => habit.Id).ToList();
            var logs = await habitLogRepository.ProjectAsync(
                log => pendingIds.Contains(log.HabitId) && log.Date >= cutoff
                    && (previousCutoff == null || log.Date < previousCutoff),
                query => query.Select(log => new HabitMetricLog(log.HabitId, log.Date, log.Value, false)),
                cancellationToken);
            foreach (var log in logs)
                logsByHabit[log.HabitId].Add(log);

            var continuingHabits = new List<Habit>();
            foreach (var habit in pendingHabits)
            {
                var metrics = HabitMetricsCalculator.CalculateProjected(
                    habit, logsByHabit[habit.Id], today, weekStartDay, userTimeZone, out var logStart);
                if (windowDays < AppConstants.StreakLogWindowDays && logStart < cutoff)
                    continuingHabits.Add(habit);
                else
                    maxCurrentStreak = Math.Max(maxCurrentStreak, metrics.CurrentStreak);
            }

            pendingHabits = continuingHabits;
            previousCutoff = cutoff;
            windowDays = Math.Min(windowDays * 2, AppConstants.StreakLogWindowDays);
        }

        return maxCurrentStreak;
    }

    private async Task<(int Early, int Night)> CountTimeOfDayLogsAsync(
        IReadOnlyList<Guid> habitIds, IReadOnlySet<string> earnedIds,
        TimeZoneInfo userTimeZone, CancellationToken cancellationToken)
    {
        var counts = await TimeOfDayAchievementCounts.ReadAsync(habitLogRepository, habitIds, earnedIds, userTimeZone, cancellationToken);
        return (counts.Early, counts.Night);
    }
}
