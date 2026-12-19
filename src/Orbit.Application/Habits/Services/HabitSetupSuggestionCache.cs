using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Orbit.Domain.Models;

namespace Orbit.Application.Habits.Services;

/// <summary>
/// Owns the per-user cache entries for a habit setup suggestion: their keys and their lifetimes.
/// The suggest-setup and phrase-reader handlers both go through this type, so an answer for one title
/// serves both and the two writers cannot drift apart.
/// The schedule entry holds the answer of the schedule stage and has its own key, so it is never read as
/// a full answer. It also records whether the allowance message of this creation is paid. Suggest-setup
/// pays it and a phrase read does not.
/// </summary>
internal static class HabitSetupSuggestionCache
{
    private static readonly TimeSpan Ttl = TimeSpan.FromHours(1);
    private static readonly TimeSpan ScheduleTtl = TimeSpan.FromMinutes(10);
    private const string FullPrefix = "suggest-setup";
    private const string SchedulePrefix = "suggest-setup-schedule";

    private sealed record ScheduleEntry(HabitSetupSuggestion Suggestion, bool IsPaid);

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
        [NotNullWhen(true)] out HabitSetupSuggestion? suggestion)
    {
        suggestion = cache.Get<ScheduleEntry>(BuildKey(SchedulePrefix, userId, title, language))?.Suggestion;
        return suggestion is not null;
    }

    public static bool TryGetPaidSchedule(
        IMemoryCache cache,
        Guid userId,
        string title,
        string language,
        [NotNullWhen(true)] out HabitSetupSuggestion? suggestion)
    {
        var entry = cache.Get<ScheduleEntry>(BuildKey(SchedulePrefix, userId, title, language));
        suggestion = entry is { IsPaid: true } ? entry.Suggestion : null;
        return suggestion is not null;
    }

    /// <summary>
    /// Stores the answer of the schedule stage. An unpaid answer never replaces a paid one, so a phrase
    /// read that ends after a paid request does not make the person pay a second time.
    /// </summary>
    public static void SetSchedule(
        IMemoryCache cache,
        Guid userId,
        string title,
        string language,
        HabitSetupSuggestion suggestion,
        bool isPaid)
    {
        if (!isPaid && TryGetPaidSchedule(cache, userId, title, language, out _))
            return;

        cache.Set(BuildKey(SchedulePrefix, userId, title, language), new ScheduleEntry(suggestion, isPaid), ScheduleTtl);
    }

    public static void RemoveSchedule(IMemoryCache cache, Guid userId, string title, string language) =>
        cache.Remove(BuildKey(SchedulePrefix, userId, title, language));

    private static string BuildKey(string prefix, Guid userId, string title, string language)
    {
        var normalizedTitle = title.Trim().ToLowerInvariant();
        var titleHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedTitle)));
        return $"{prefix}:{userId}:{titleHash}:{language.ToLowerInvariant()}";
    }
}
