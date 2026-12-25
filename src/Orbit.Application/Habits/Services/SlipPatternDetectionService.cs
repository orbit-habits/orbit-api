using Orbit.Domain.Entities;
using Orbit.Domain.Models;

namespace Orbit.Application.Habits.Services;

public static class SlipPatternDetectionService
{
    private const int LookbackDays = 60;
    private const int MinTotalLogs = 3;
    private const int MinBucketCountForTimePeak = 3;

    public static SlipPattern? DetectPattern(
        IReadOnlyList<HabitLog> logs,
        Guid habitId,
        TimeZoneInfo userTimeZone, DateTime? nowAtUtc = null)
    {
        var createdAtUtcCutoff = (nowAtUtc ?? DateTime.UtcNow).AddDays(-LookbackDays);
        var recentLogs = logs.Where(l => l.Value > 0 && l.CreatedAtUtc >= createdAtUtcCutoff).ToList();

        if (recentLogs.Count < MinTotalLogs)
            return null;

        var localEntries = recentLogs.Select(l =>
        {
            var localTime = TimeZoneInfo.ConvertTimeFromUtc(l.CreatedAtUtc, userTimeZone);
            int? hour = DateOnly.FromDateTime(localTime) == l.Date ? localTime.Hour : null;
            return (l.Date.DayOfWeek, Hour: hour);
        }).ToList();

        var dayGroups = localEntries
            .GroupBy(e => e.DayOfWeek)
            .Where(g => g.Count() >= MinTotalLogs)
            .ToList();

        if (dayGroups.Count == 0)
            return null;

        SlipPattern? strongest = null;

        foreach (var dayGroup in dayGroups)
        {
            var topBucket = dayGroup
                .Where(e => e.Hour.HasValue)
                .GroupBy(e => e.Hour!.Value / 2)
                .OrderByDescending(g => g.Count())
                .FirstOrDefault();

            int? peakHour = topBucket?.Count() >= MinBucketCountForTimePeak
                ? topBucket!.Key * 2 + 1
                : null;

            var occurrenceCount = dayGroup.Count();
            var confidence = (double)occurrenceCount / recentLogs.Count;

            var pattern = new SlipPattern(
                habitId,
                dayGroup.Key,
                peakHour,
                occurrenceCount,
                confidence);

            if (strongest is null || confidence > strongest.Confidence)
                strongest = pattern;
        }

        return strongest;
    }
}
