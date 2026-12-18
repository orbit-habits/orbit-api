using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Orbit.Domain.Models;

namespace Orbit.Application.Habits.Services;

/// <summary>
/// Owns the per-user cache entries for a habit setup suggestion: their keys and their lifetimes.
/// The suggest-setup and phrase-reader handlers both read and write the full entry through this type,
/// so a suggestion for one title serves both and the two writers cannot drift apart.
/// The schedule entry holds the answer of the schedule stage and has its own key, so it is never read as
/// a full answer. It also records that the allowance message of this creation is paid.
/// </summary>
internal static class HabitSetupSuggestionCache
{
    private static readonly TimeSpan Ttl = TimeSpan.FromHours(1);
    private static readonly TimeSpan ScheduleTtl = TimeSpan.FromMinutes(10);
    private const string FullPrefix = "suggest-setup";
    private const string SchedulePrefix = "suggest-setup-schedule";

    public static bool TryGet(
        IMemoryCache cache,
        Guid userId,
        string title,
        string language,
        [NotNullWhen(true)] out HabitSetupSuggestion? suggestion) =>
        cache.TryGetValue(BuildKey(FullPrefix, userId, title, language), out suggestion) && suggestion is not null;

    public static void Set(
        IMemoryCache cache,
        Guid userId,
        string title,
        string language,
        HabitSetupSuggestion suggestion) =>
        cache.Set(BuildKey(FullPrefix, userId, title, language), suggestion, Ttl);

    public static bool TryGetSchedule(
        IMemoryCache cache,
        Guid userId,
        string title,
        string language,
        [NotNullWhen(true)] out HabitSetupSuggestion? suggestion) =>
        cache.TryGetValue(BuildKey(SchedulePrefix, userId, title, language), out suggestion) && suggestion is not null;

    public static void SetSchedule(
        IMemoryCache cache,
        Guid userId,
        string title,
        string language,
        HabitSetupSuggestion suggestion) =>
        cache.Set(BuildKey(SchedulePrefix, userId, title, language), suggestion, ScheduleTtl);

    public static void RemoveSchedule(IMemoryCache cache, Guid userId, string title, string language) =>
        cache.Remove(BuildKey(SchedulePrefix, userId, title, language));

    private static string BuildKey(string prefix, Guid userId, string title, string language)
    {
        var normalizedTitle = title.Trim().ToLowerInvariant();
        var titleHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedTitle)));
        return $"{prefix}:{userId}:{titleHash}:{language.ToLowerInvariant()}";
    }
}
