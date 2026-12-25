using MediatR;
using Microsoft.Extensions.Logging;
using Orbit.Application.Common;
using Orbit.Application.Gamification.Services;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Gamification.Queries;

public record AchievementDto(
    string Id,
    string Name,
    string Description,
    string Category,
    string Rarity,
    int XpReward,
    string IconKey,
    bool IsEarned,
    DateTime? EarnedAtUtc,
    int? ProgressCurrent = null,
    int? ProgressTarget = null);

public record AchievementsResponse(IReadOnlyList<AchievementDto> Achievements);

public record GetAchievementsQuery(Guid UserId, bool ReconcileAchievements = true) : IRequest<Result<AchievementsResponse>>;

public class GetAchievementsQueryHandler(
    IGenericRepository<User> userRepository,
    IGenericRepository<UserAchievement> achievementRepository,
    IFeatureFlagService featureFlagService,
    IAchievementProgressService progressService,
    IGamificationService gamificationService,
    IProductAnalytics productAnalytics,
    ILogger<GetAchievementsQueryHandler> logger) : IRequestHandler<GetAchievementsQuery, Result<AchievementsResponse>>
{
    public async Task<Result<AchievementsResponse>> Handle(GetAchievementsQuery request, CancellationToken cancellationToken)
    {
        var user = await userRepository.GetByIdAsync(request.UserId, cancellationToken);
        if (user is null)
            return Result.Failure<AchievementsResponse>(ErrorMessages.UserNotFound);

        if (!user.HasProAccess)
        {
            var enabledFlags = await featureFlagService.GetEnabledKeysForUserAsync(
                request.UserId,
                cancellationToken);
            if (!GamificationAccess.IsUnlocked(user, enabledFlags))
                return Result.PayGateFailure<AchievementsResponse>("Gamification is a Pro feature. Upgrade to unlock!");
        }

        if (request.ReconcileAchievements)
            await gamificationService.ReconcileFoundingAchievementsAsync(request.UserId, cancellationToken);

        var (earned, achievements) = await AchievementListBuilder.BuildAsync(
            user, achievementRepository, progressService, cancellationToken);

        AnalyticsCapture.SafeCaptureUserEvent(
            productAnalytics,
            logger,
            user,
            "achievements_viewed",
            new Dictionary<string, object>
            {
                ["isPro"] = user.HasProAccess,
                ["earnedCount"] = earned.Count
            });

        return Result.Success(new AchievementsResponse(achievements));
    }
}

/// <summary>The one achievement list that the achievements screen and the gamification profile show.</summary>
internal static class AchievementListBuilder
{
    public static async Task<(List<UserAchievement> Earned, List<AchievementDto> Achievements)> BuildAsync(
        User user,
        IGenericRepository<UserAchievement> achievementRepository,
        IAchievementProgressService progressService,
        CancellationToken cancellationToken)
    {
        var earned = (await achievementRepository.FindAsync(a => a.UserId == user.Id, cancellationToken))
            .Where(a => AchievementDefinitions.GetById(a.AchievementId) is not null)
            .ToList();
        var earnedMap = earned.ToDictionary(a => a.AchievementId, a => a.EarnedAtUtc);

        var metrics = await progressService.LoadAsync(user, earnedMap.Keys.ToHashSet(), cancellationToken);

        var achievements = AchievementDefinitions.All
            .Where(def => !def.IsRetired || earnedMap.ContainsKey(def.Id))
            .Select(def =>
        {
            var isEarned = earnedMap.TryGetValue(def.Id, out var earnedAt);
            var (progressCurrent, progressTarget) = AchievementProgressCalculator.Compute(def, metrics, isEarned);
            return new AchievementDto(
                def.Id, def.Name, def.Description,
                def.Category.ToString(), def.Rarity.ToString(),
                def.XpReward, def.IconKey, isEarned, isEarned ? earnedAt : null,
                progressCurrent, progressTarget);
        }).ToList();

        return (earned, achievements);
    }
}
