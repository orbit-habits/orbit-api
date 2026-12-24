using Orbit.Application.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Models;

namespace Orbit.Application.Habits.Services;

public static class HabitMetricsCalculator
{

    public static DateOnly GetStreakLogCutoff(DateOnly today) => today.AddDays(-AppConstants.MetricsLogWindowDays);

    public static HabitMetrics Calculate(
        Habit habit,
        DateOnly today,
        int weekStartDay,
        TimeZoneInfo? userTimeZone = null)
    {
        return Calculate(habit, habit.Logs, today, weekStartDay, userTimeZone);
    }

    public static HabitMetrics Calculate(
        Habit habit,
        IReadOnlyCollection<HabitLog> logs,
        DateOnly today,
        int weekStartDay,
        TimeZoneInfo? userTimeZone = null)
    {
        return CalculateProjected(
            habit,
            logs.Select(log => new HabitMetricLog(log.HabitId, log.Date, log.Value, log.IsDeleted)).ToList(),
            today,
            weekStartDay,
            userTimeZone);
    }

    public static HabitMetrics CalculateProjected(
        Habit habit,
        IReadOnlyCollection<HabitMetricLog> logs,
        DateOnly today,
        int weekStartDay,
        TimeZoneInfo? userTimeZone = null) =>
        CalculateProjected(habit, logs, today, weekStartDay, userTimeZone, out _);

    /// <summary>
    /// Also returns the earliest log date that can affect the current streak, including a partial
    /// flexible window or the history needed to infer a legacy schedule anchor.
    /// </summary>
    public static HabitMetrics CalculateProjected(
        Habit habit,
        IReadOnlyCollection<HabitMetricLog> logs,
        DateOnly today,
        int weekStartDay,
        TimeZoneInfo? userTimeZone,
        out DateOnly? currentStreakLogStart)
    {
        var logDates = logs.Where(l => l.Value > 0).Select(l => l.Date).Distinct().ToHashSet();
        var habitStartDate = ResolveHabitStartDate(habit, logs, weekStartDay, userTimeZone);
        var turns = HabitTurns.NewestFirst(
            habit,
            logs.Where(log => !log.IsDeleted && log.Value > 0).Select(log => log.Date),
            today,
            habitStartDate,
            weekStartDay);

        var currentStreak = CalculateCurrentStreak(turns, out currentStreakLogStart);
        if (habit.ScheduledStartDate is null
            && (habit.Schedule is HabitSchedule.Recurring or HabitSchedule.Flexible) && !habit.IsBadHabit)
        {
            var createdDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(
                habit.CreatedAtUtc, userTimeZone ?? TimeZoneInfo.Utc));
            var legacyHistoryStart = habit.NextDueDate.AddDays(-AppConstants.StreakLogWindowDays);
            if (legacyHistoryStart < createdDate)
                legacyHistoryStart = createdDate;
            if (legacyHistoryStart < habit.NextDueDate
                && (currentStreakLogStart is null || legacyHistoryStart < currentStreakLogStart))
                currentStreakLogStart = legacyHistoryStart;
        }
        var longestStreak = CalculateLongestStreak(turns);
        var weeklyCompletionRate = CalculateCompletionRate(turns, today, 7);
        var monthlyCompletionRate = CalculateCompletionRate(turns, today, 30);
        var totalCompletions = logDates.Count;
        var lastCompletedDate = logDates.Count > 0 ? logDates.Max() : (DateOnly?)null;

        return new HabitMetrics(
            currentStreak,
            longestStreak,
            weeklyCompletionRate,
            monthlyCompletionRate,
            totalCompletions,
            lastCompletedDate);
    }

    public static DateOnly GetUserToday(User user)
    {
        var timeZone = user.TimeZone is not null
            ? TimeZoneInfo.FindSystemTimeZoneById(user.TimeZone)
            : TimeZoneInfo.Utc;

        var userNow = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, timeZone);
        return DateOnly.FromDateTime(userNow);
    }

    private static DateOnly ResolveHabitStartDate(
        Habit habit,
        IReadOnlyCollection<HabitMetricLog> logs,
        int weekStartDay,
        TimeZoneInfo? userTimeZone)
    {
        if (habit.ScheduledStartDate is { } scheduledStart)
            return scheduledStart;

        var createdDate = DateOnly.FromDateTime(
            TimeZoneInfo.ConvertTimeFromUtc(habit.CreatedAtUtc, userTimeZone ?? TimeZoneInfo.Utc));
        return HasProgressingLegacyHistory(habit, logs, createdDate, weekStartDay) ? createdDate : habit.NextDueDate;
    }

    private static bool HasProgressingLegacyHistory(
        Habit habit,
        IReadOnlyCollection<HabitMetricLog> logs,
        DateOnly createdDate,
        int weekStartDay)
    {
        if ((habit.Schedule is HabitSchedule.OneTime or HabitSchedule.General) || habit.IsBadHabit)
            return false;

        var horizon = habit.NextDueDate.AddDays(-AppConstants.StreakLogWindowDays);
        var settledTurns = HabitTurns.NewestFirst(
                habit,
                logs.Where(log => !log.IsDeleted).Select(log => log.Date),
                habit.NextDueDate.AddDays(-1),
                createdDate < horizon ? horizon : createdDate,
                weekStartDay)
            .Where(turn => turn.State != HabitTurnState.Open)
            .ToList();

        return settledTurns.Count > 0 && settledTurns.All(turn => turn.State == HabitTurnState.Done);
    }

    private static int CalculateCurrentStreak(List<HabitTurn> turns, out DateOnly? currentStreakLogStart)
    {
        currentStreakLogStart = null;
        var streak = 0;

        foreach (var turn in turns)
        {
            currentStreakLogStart = turn.Start;
            if (turn.State == HabitTurnState.Missed)
                break;
            if (turn.State == HabitTurnState.Done)
                streak++;
        }

        return streak;
    }

    private static int CalculateLongestStreak(List<HabitTurn> turns)
    {
        var longest = 0;
        var run = 0;

        foreach (var turn in turns.Where(turn => turn.State != HabitTurnState.Open))
        {
            run = turn.State == HabitTurnState.Done ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }

        return longest;
    }

    /// <summary>
    /// The share of the turns that end in the last days and are done. A done turn counts at once, and an open turn
    /// counts for nothing until it ends.
    /// </summary>
    private static decimal CalculateCompletionRate(List<HabitTurn> turns, DateOnly today, int daysBack)
    {
        var settled = turns
            .Where(turn => turn.State != HabitTurnState.Open && turn.End >= today.AddDays(-daysBack))
            .ToList();

        return settled.Count == 0
            ? 0
            : Math.Round((decimal)settled.Count(turn => turn.State == HabitTurnState.Done) / settled.Count * 100, 2);
    }
}
