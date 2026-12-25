using Orbit.Application.Chat;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Tests.Chat;

/// <summary>The today facts of habits that a test holds in memory, and the part kind of each card.</summary>
internal static class TestCards
{
    internal static HabitTodaySnapshot Snapshot(IReadOnlyList<Habit> habits, DateOnly today)
    {
        var days = habits.SelectMany(habit => habit.Logs
                .Where(log => !log.IsDeleted && log.Date == today)
                .GroupBy(log => log.Date)
                .Select(group => new HabitScheduleLogDay(
                    habit.Id,
                    group.Key,
                    group.Count(log => log.Value > 0 && log.IsSlip != true),
                    group.Count(log => log.Value == 0),
                    true)))
            .ToList();
        return HabitTodaySnapshot.Build(habits, today, 1, days, new HashSet<Guid>());
    }

    internal static string KindOf(object block) => block switch
    {
        HabitListCard => "habitList",
        GoalListCard => "goalList",
        MetricsCard => "metrics",
        PeriodInsightCard => "periodInsight",
        DaySummaryCard => "daySummary",
        StreakCard => "streak",
        GamificationCard => "gamification",
        HabitMonthCard => "habitMonth",
        CalendarCard => "calendar",
        RecordListCard => "recordList",
        AccountRowsCard => "accountRows",
        PeriodTotalCard => "periodTotal",
        PeriodComparisonCard => "periodComparison",
        _ => throw new ArgumentOutOfRangeException(nameof(block))
    };
}
