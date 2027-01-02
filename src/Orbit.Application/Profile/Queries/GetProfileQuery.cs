using System.Text.Json.Serialization;
using MediatR;
using Orbit.Application.ApiKeys.Services;
using Orbit.Application.Common;
using Orbit.Application.Gamification;
using Orbit.Application.Profile.Commands;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Profile.Queries;

public record ProfileResponse(
    Guid UserId,
    string Name,
    string Email,
    string? TimeZone,
    /// <summary>Installed 1.1.4 builds from before 2026-08-15 require it in their profile schema. It goes once AppConfig MinSupportedVersion is above 1.1.4 (infra/minimum-supported-version.md).</summary>
    bool AiMemoryEnabled,
    bool AiSummaryEnabled,
    bool HasCompletedOnboarding,
    bool HasCompletedTour,
    bool HasCreatedFirstHabit,
    bool HasLoggedFirstHabit,
    bool HasTriedAi,
    bool HasCompletedOnboardingChecklist,
    string? Language,
    string Plan,
    bool HasProAccess,
    bool IsTrialActive,
    DateTime? TrialEndsAt,
    DateTime? PlanExpiresAt,
    int AiMessagesUsed,
    int AiMessagesLimit,
    bool HasImportedCalendar,
    bool HasSeenImportPrompt,
    bool HasGoogleConnection,
    string? SubscriptionInterval,
    string? SubscriptionSource,
    bool IsLifetimePro,
    int WeekStartDay,
    int TotalXp,
    int Level,
    string LevelTitle,
    /// <summary>Installed 1.1.4 builds from before 2026-09-26 require it in their profile schema. It goes once AppConfig MinSupportedVersion is above 1.1.4 (infra/minimum-supported-version.md).</summary>
    int AdRewardsClaimedToday,
    int CurrentStreak,
    int LongestStreak,
    int StreakFreezesAvailable,
    string? ThemePreference,
    string? ColorScheme,
    bool GoogleCalendarAutoSyncEnabled,
    GoogleCalendarAutoSyncStatus GoogleCalendarAutoSyncStatus,
    DateTime? GoogleCalendarLastSyncedAt,
    bool CanViewGamification,
    /// <summary>Always null. The published API document lists it, so it goes with the two fields above, once AppConfig MinSupportedVersion is above 1.1.4 (infra/minimum-supported-version.md).</summary>
    string? Handle,
    /// <summary>The published API document lists it, so it goes with the fields above, once AppConfig MinSupportedVersion is above 1.1.4 (infra/minimum-supported-version.md).</summary>
    bool SocialOptIn,
    bool ProactiveAiEnabled,
    /// <summary>The previous name of <see cref="HasTriedAi"/>, sent with the same value until the contract stage.</summary>
    [property: Obsolete("Read hasTriedAi.")][property: JsonPropertyName("hasTriedAstra")] bool PreviousHasTriedAi,
    /// <summary>The previous name of <see cref="ProactiveAiEnabled"/>, sent with the same value until the contract stage.</summary>
    [property: Obsolete("Read proactiveAiEnabled.")][property: JsonPropertyName("proactiveAstraEnabled")] bool PreviousProactiveAiEnabled,
    bool Uses24HourClock = true,
    PublicProfileSettings? PublicProfile = null,
    bool? MarketingEmailConsent = null,
    DateOnly? LastCompletionDate = null,
    int? ActiveApiKeyCount = null,
    string? BillingProvider = null,
    string? AiMessagesPeriod = null,
    DateTime? AiMessagesResetsAt = null,
    bool MascotMotionEnabled = true,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] bool? ShowGeneralOnToday = null,
    bool CanKeepCurrentSession = true);

public record GetProfileQuery(Guid UserId) : IRequest<Result<ProfileResponse>>;

/// <summary>Groups the services used to resolve streaks as of the user's local day.</summary>
public record ProfileStreakServices(IUserDateService UserDateService, IUserStreakService UserStreakService);

public class GetProfileQueryHandler(
    IGenericRepository<User> userRepository,
    IGenericRepository<ApiKey> apiKeyRepository,
    IGenericRepository<StreakFreeze> streakFreezeRepository,
    IHabitLogReader habitLogReader,
    ProfileStreakServices streakServices,
    IFeatureFlagService featureFlagService,
    IPayGateService payGate) : IRequestHandler<GetProfileQuery, Result<ProfileResponse>>
{
    public async Task<Result<ProfileResponse>> Handle(GetProfileQuery request, CancellationToken cancellationToken)
    {
        var user = await userRepository.GetByIdAsync(request.UserId, cancellationToken);

        if (user is null)
            return Result.Failure<ProfileResponse>(ErrorMessages.UserNotFound);

        var aiMessageLimit = await payGate.GetAiMessageLimit(request.UserId, cancellationToken);

        var currentLevel = LevelDefinitions.GetLevelForXp(user.TotalXp);
        var levelTitle = currentLevel.Title;

        var enabledFlags = await featureFlagService.GetEnabledKeysForUsersAsync([user], cancellationToken);
        var canViewGamification = GamificationAccess.IsUnlocked(user, enabledFlags[user.Id]);

        var today = await streakServices.UserDateService.GetUserTodayAsync(request.UserId, cancellationToken);
        var currentStreak = user.LastActiveDate < today.AddDays(-1)
            ? (await streakServices.UserStreakService.CalculateAsync(request.UserId, cancellationToken))?.CurrentStreak ?? 0
            : user.CurrentStreak;
        var windowStart = today.AddDays(-29);
        var recentFreezes = await streakFreezeRepository.FindAsync(
            sf => sf.UserId == request.UserId && sf.UsedOnDate >= windowStart,
            cancellationToken);
        var freezesAvailable = Math.Max(0, AppConstants.MaxStreakFreezesPerMonth - recentFreezes.Count);
        var liveCompletionDate = await habitLogReader.GetLastCompletionDateAsync(request.UserId, cancellationToken);
        var lastCompletionDate = user.GetLastCompletionDate(liveCompletionDate);
        var nowAtUtc = DateTime.UtcNow;
        var activeApiKeyCount = await apiKeyRepository.CountAsync(
            ActiveApiKeyPredicate.ForUser(request.UserId, nowAtUtc),
            cancellationToken);

        return Result.Success(new ProfileResponse(
            user.Id,
            user.Name,
            user.Email,
            user.TimeZone,
            false,
            user.AiSummaryEnabled,
            user.HasCompletedOnboarding,
            user.HasCompletedTour,
            user.HasCreatedFirstHabit,
            user.HasLoggedFirstHabit,
            user.HasTriedAi,
            user.HasCompletedOnboardingChecklist,
            user.Language,
            user.HasProAccess ? "pro" : "free",
            user.HasProAccess,
            user.IsTrialActive,
            user.TrialEndsAt,
            user.PlanExpiresAt,
            user.GetAiMessagesUsedForQuota(today),
            aiMessageLimit,
            user.HasImportedCalendar,
            user.HasSeenImportPrompt,
            user.GoogleAccessToken is not null,
            user.SubscriptionInterval?.ToString().ToLowerInvariant(),
            user.SubscriptionSource.ToApiValue(),
            user.IsLifetimePro,
            user.WeekStartDay,
            user.TotalXp,
            currentLevel.Level,
            levelTitle,
            user.LastAdRewardLocalDate == today
                ? user.AdRewardsClaimedToday
                : 0,
            currentStreak,
            user.LongestStreak,
            freezesAvailable,
            user.ThemePreference,
            ColorSchemes.Granted,
            user.GoogleCalendarAutoSyncEnabled,
            user.GoogleCalendarAutoSyncStatus ?? GoogleCalendarAutoSyncStatus.Idle,
            user.GoogleCalendarLastSyncedAt,
            canViewGamification,
            null,
            false,
            user.EffectiveProactivePushEnabled,
            user.HasTriedAi,
            user.EffectiveProactivePushEnabled,
            TimeFormatResolver.Uses24HourClock(user.Uses24HourClockPreference, user.TimeZone),
            null,
            user.MarketingEmailConsent,
            lastCompletionDate,
            activeApiKeyCount,
            user.SubscriptionSource.ToBillingProvider(),
            AiAllowancePeriod.ActiveFor(today, user.HasProAccess, user.WeekStartDay, user.AiMessagesWeekStart).Name,
            AiAllowanceReset.GetResetsAtUtc(user, today),
            user.MascotMotionEnabled,
            user.ShowGeneralOnToday));
    }
}
