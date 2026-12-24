namespace Orbit.Domain.Models;

/// <summary><c>HasRate</c> is false while no turn of the habit is over or done. Then both rates are 0 and no screen shows them.</summary>
public record HabitMetrics(
    int CurrentStreak,
    int LongestStreak,
    decimal WeeklyCompletionRate,
    decimal MonthlyCompletionRate,
    int TotalCompletions,
    DateOnly? LastCompletedDate,
    Guid? HabitId = null,
    string? HabitTitle = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] PeriodHabitMetrics? Period = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? SourceRevision = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] PeriodMetricSeries? PeriodSeries = null,
    bool HasRate = true);
