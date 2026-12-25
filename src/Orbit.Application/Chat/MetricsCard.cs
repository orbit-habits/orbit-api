using Orbit.Application.Habits.Queries;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat;

public record MetricsCard(
    string Period,
    int CompletionRate,
    int TotalCompletions,
    int TotalScheduled,
    int ActiveDays,
    int CurrentStreak,
    int BestStreak,
    bool HasData,
    string SurfaceId,
    CompletionSeries? Series = null,
    string? TopHabitName = null,
    string? TopHabitEmoji = null,
    Guid? HabitId = null,
    string? HabitTitle = null,
    decimal? WeeklyCompletionRate = null,
    decimal? MonthlyCompletionRate = null,
    DateOnly? LastCompletedDate = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] PeriodHabitMetrics? PeriodMetrics = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] ReadBlockMetadata? Read = null) : ReadBlockCard;

public static partial class MetricsCardBuilder
{
    public static MetricsCard BuildPeriod(PeriodTotalCard total)
    {
        var metrics = total.Metrics;
        return new("week", (int)Math.Round(metrics.CompletionRate ?? 0), total.Value,
            metrics.ScheduledDates, metrics.DistinctLoggedDates, metrics.CurrentStreak, metrics.BestStreak,
            total.Value > 0 || metrics.ScheduledDates > 0, "progress", total.Series.Points.Count == 0 ? null : total.Series,
            HabitId: total.HabitId, HabitTitle: total.HabitTitle, PeriodMetrics: metrics);
    }

    public static MetricsCard BuildHabit(HabitMetrics metrics) => new(
        "habit", (int)Math.Round(metrics.Period?.CompletionRate ?? 0), metrics.TotalCompletions,
        metrics.Period?.ScheduledDates ?? 0, metrics.Period?.DistinctLoggedDates ?? 0,
        metrics.CurrentStreak, metrics.LongestStreak, metrics.TotalCompletions > 0 || metrics.Period?.ScheduledDates > 0,
        "habit", HabitSeries(metrics),
        HabitId: metrics.HabitId, HabitTitle: metrics.HabitTitle,
        WeeklyCompletionRate: metrics.HasRate ? metrics.WeeklyCompletionRate : null,
        MonthlyCompletionRate: metrics.HasRate ? metrics.MonthlyCompletionRate : null,
        LastCompletedDate: metrics.LastCompletedDate, PeriodMetrics: metrics.Period);

    private static CompletionSeries? HabitSeries(HabitMetrics metrics)
    {
        if (metrics.PeriodSeries is not { } series || metrics.Period is { } period
            && series.Points.Sum(point => point.Completed) != period.PositiveLogRecords)
            return null;
        return new(series.Granularity, series.Points.Select(point => new CompletionSeriesPoint(
            point.StartDate, point.EndDate, point.Scheduled, point.Completed, point.CompletionRate)).ToList());
    }
}
