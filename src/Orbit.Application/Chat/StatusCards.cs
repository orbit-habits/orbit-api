using System.Globalization;
using System.Text.Json.Serialization;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Habits.Queries;

namespace Orbit.Application.Chat;

public record DaySummaryCard(
    DateOnly Date, int Due, int Done, int? CompletionRate,
    int OverdueCount, int CurrentStreak, string SurfaceId = "today",
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<HabitListCardItem>? Rows = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TotalRows = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Orbit.Domain.Models.ReadBlockMetadata? Read = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateOnly? DateTo = null) : ReadBlockCard;

public record StreakAchievement(string Id, string IconKey, DateTime EarnedAt);

public record StreakAchievementDisc(string Id, string IconKey, DateTime? EarnedAt);

public sealed record GamificationCard(
    GamificationOverviewPayload State,
    string SurfaceId = "progress",
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Orbit.Domain.Models.ReadBlockMetadata? Read = null);

public record StreakCard(
    int CurrentStreak, int LongestStreak, int Level, int TotalXp, int XpForNextLevel,
    DateOnly? LastActiveDate, bool IsFrozenToday, IReadOnlyList<DateOnly> RecentFreezeDates,
    IReadOnlyList<StreakAchievement> RecentAchievements,
    string SurfaceId = "progress",
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<StreakAchievementDisc>? AchievementDiscs = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GamificationOverviewPayload? State = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Orbit.Domain.Models.ReadBlockMetadata? Read = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateOnly? FirstEligibleDate = null) : ReadBlockCard;

public record CalendarCardEvent(string Title, string Start, string? End, bool IsAllDay,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Id = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CalendarName = null);

public record CalendarCardSync(bool Enabled, string Status, DateTime? LastSyncedAt, bool? HasGoogleConnection = null);

public record CalendarCard(
    IReadOnlyList<CalendarCardEvent> Events,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CalendarCardSync? Sync,
    string SurfaceId = "calendar",
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<Orbit.Application.Calendar.Queries.UserCalendarItem>? Calendars = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<Orbit.Application.Calendar.Queries.CalendarSyncSuggestionItem>? Suggestions = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Orbit.Domain.Models.ReadBlockMetadata? Read = null) : ReadBlockCard;

public static class StatusCardBuilder
{
    internal static bool IsSupported(string kind, Orbit.Domain.Models.AgentClientContext? client) => kind switch
    {
        "daySummary" => client?.SupportsDaySummaryCard == true,
        "streak" => client?.SupportsStreakCard == true,
        "calendar" => client?.SupportsCalendarCard == true,
        "gamification" => client?.SupportsParts == true
            && client.PartKinds?.Contains(kind, StringComparer.Ordinal) == true,
        _ => false
    };

    public static DaySummaryCard BuildDay(
        DateOnly date, RetrospectiveMetrics metrics, int overdueCount, IReadOnlyList<HabitListCardItem>? rows = null) =>
        new(date, metrics.TotalScheduled,
            metrics.CompletionSeries?.Points.SingleOrDefault()?.Completed ?? 0,
            metrics.TotalScheduled == 0 ? null : metrics.CompletionRate,
            overdueCount, metrics.CurrentStreak, Rows: rows?.Take(20).ToList() ?? [], TotalRows: rows?.Count ?? 0);

    public static StreakCard? BuildStreak(GamificationOverviewPayload? payload)
    {
        if (payload?.Profile is not { } profile || payload.Streak is not { } streak)
            return null;

        var achievements = payload.Achievements?.Achievements ?? profile.Achievements;
        var earned = achievements.Where(item => item.EarnedAtUtc.HasValue)
            .OrderByDescending(item => item.EarnedAtUtc).ToList();
        var discs = earned.Concat(achievements.Where(item => !item.EarnedAtUtc.HasValue))
            .Take(6)
            .Select(item => new StreakAchievementDisc(item.Id, item.IconKey, item.EarnedAtUtc))
            .ToList();
        return new StreakCard(
            streak.CurrentStreak, streak.LongestStreak, profile.Level, profile.TotalXp,
            profile.XpForNextLevel, streak.LastActiveDate, streak.IsFrozenToday,
            streak.RecentFreezeDates,
            earned
                .Take(6)
                .Select(item => new StreakAchievement(item.Id, item.IconKey, item.EarnedAtUtc!.Value))
                .ToList(),
            AchievementDiscs: discs, State: payload, FirstEligibleDate: payload.FirstEligibleDate);
    }

    public static CalendarCard? BuildCalendar(CalendarOverviewPayload? payload)
    {
        if (payload is null)
            return null;

        var events = payload.Events
            .OrderBy(item => item.StartUtc)
            .ThenBy(item => item.StartDate, StringComparer.Ordinal)
            .Take(10)
            .Select(item => new CalendarCardEvent(
                item.Title,
                item.StartTime is null
                    ? item.StartDate ?? string.Empty
                    : item.StartUtc?.ToString("O", CultureInfo.InvariantCulture) ?? item.StartDate ?? string.Empty,
                item.StartTime is null
                    ? null
                    : item.EndUtc?.ToString("O", CultureInfo.InvariantCulture) ?? item.EndTime,
                item.StartTime is null,
                item.Id,
                item.CalendarName?.Contains('@') == true ? null : item.CalendarName))
            .ToList();
        var sync = payload.AutoSyncState is { } state
            ? new CalendarCardSync(state.Enabled, state.Status.ToString(), state.LastSyncedAt, state.HasGoogleConnection)
            : null;
        return new CalendarCard(events, sync, Calendars: payload.Calendars, Suggestions: payload.Suggestions);
    }
}
