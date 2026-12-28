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
        var turns = HabitTurns.CountedNewestFirst(
            habit,
            logs.Where(log => !log.IsDeleted && log.Value > 0).Select(log => log.Date),
            today,
            habitStartDate,
            weekStartDay);

        var currentStreak = CalculateCurrentStreak(turns, out currentStreakLogStart);
        if (habit.Schedule == HabitSchedule.Flexible && currentStreakLogStart < habitStartDate)
            currentStreakLogStart = habitStartDate;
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
        var longestStreak = CalculateLongestStreak(FinishedForRecord(habit, turns, today));
        var weeklyCompletionRate = CalculateCompletionRate(habit, turns, today, 7);
        var monthlyCompletionRate = CalculateCompletionRate(habit, turns, today, 30);
        var totalCompletions = logDates.Count;
        var lastCompletedDate = logDates.Count > 0 ? logDates.Max() : (DateOnly?)null;

        return new HabitMetrics(
            currentStreak,
            longestStreak,
            weeklyCompletionRate,
            monthlyCompletionRate,
            totalCompletions,
            lastCompletedDate,
            HasRate: SettledTurns(habit, turns, today).Any());
    }

    public static DateOnly GetUserToday(User user)
    {
        var timeZone = user.TimeZone is not null
            ? TimeZoneInfo.FindSystemTimeZoneById(user.TimeZone)
            : TimeZoneInfo.Utc;

        var userNow = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, timeZone);
        return DateOnly.FromDateTime(userNow);
    }

    /// <summary>
    /// The first day that the numbers of a habit count. A legacy habit has no stored start: it began on its creation day
    /// when each turn before its due date holds a log, and on its due date in any other case.
    /// </summary>
    public static DateOnly ResolveHabitStartDate(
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

        var resolvedDates = logs.Where(log => !log.IsDeleted).Select(log => log.Date).ToHashSet();
        var horizon = habit.NextDueDate.AddDays(-AppConstants.StreakLogWindowDays);
        var firstCandidate = createdDate < horizon ? horizon : createdDate;
        if (HabitTurns.CountsByPeriod(habit))
        {
            var turnsBeforeDue = HabitTurns
                .NewestFirst(habit, resolvedDates, habit.NextDueDate.AddDays(-1), firstCandidate, weekStartDay)
                .Where(turn => turn.State == HabitTurnState.Done || turn.End < habit.NextDueDate)
                .ToList();
            return turnsBeforeDue.Count > 0 && turnsBeforeDue.All(turn => turn.State == HabitTurnState.Done);
        }

        var expectedBeforeDue = Enumerable.Range(0, Math.Max(0, habit.NextDueDate.DayNumber - firstCandidate.DayNumber))
            .Select(firstCandidate.AddDays)
            .Where(date => HabitScheduleService.IsHabitDueOnDateForStreakLookback(habit, date, createdDate))
            .ToList();
        return expectedBeforeDue.Count > 0 && expectedBeforeDue.All(resolvedDates.Contains);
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

    /// <summary>
    /// The turns that the record of the habit counts. For a habit to avoid, a turn of one day counts only when that day ends, as
    /// the clean days of <see cref="HabitCleanDays.Count"/> do, so the record never passes a run that never stopped.
    /// A turn after the end date stays as <see cref="HabitTurns.CountedNewestFirst"/> gives it.
    /// </summary>
    private static List<HabitTurn> FinishedForRecord(Habit habit, List<HabitTurn> turns, DateOnly today) =>
        habit.IsBadHabit
            ? turns.Select(turn => turn.State == HabitTurnState.Done && turn.Start == turn.End && turn.End >= today
                && !(turn.Start > habit.EndDate)
                ? turn with { State = HabitTurnState.Open }
                : turn).ToList()
            : turns;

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
    /// counts for nothing until it ends, but after the end date of the habit no turn is open. With no settled turn in these days, the newest settled turn before them speaks.
    /// With none at all the habit has no rate yet, and
    /// <see cref="HabitMetrics.HasRate"/> says so.
    /// </summary>
    private static decimal CalculateCompletionRate(Habit habit, List<HabitTurn> turns, DateOnly today, int daysBack)
    {
        var firstDay = today.AddDays(HabitTurns.CountsByCalendarPeriod(habit) ? 1 - daysBack : -daysBack);
        var settled = SettledTurns(habit, turns, today).ToList();
        var recent = settled.Where(turn => turn.End >= firstDay).ToList();
        if (recent.Count == 0)
            recent = settled.Take(1).ToList();

        return recent.Count == 0
            ? 0
            : Math.Round((decimal)recent.Count(turn => turn.State == HabitTurnState.Done) / recent.Count * 100, 2);
    }

    private static IEnumerable<HabitTurn> SettledTurns(Habit habit, List<HabitTurn> turns, DateOnly today) =>
        turns.Where(turn => turn.Start <= today && (turn.State != HabitTurnState.Open || turn.Start > habit.EndDate));
}
