using MediatR;
using Orbit.Application.Common;
using Orbit.Application.Gamification.Services;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Gamification.Queries;

public record GamificationProfileResponse(
    int TotalXp,
    int Level,
    string LevelTitle,
    string LevelTitleKey,
    int XpForCurrentLevel,
    int XpForNextLevel,
    int? XpToNextLevel,
    int AchievementsEarned,
    int AchievementsTotal,
    IReadOnlyList<AchievementDto> Achievements,
    IReadOnlyList<UserAchievementDto> UserAchievements,
    int CurrentStreak,
    int LongestStreak,
    DateOnly? LastActiveDate,
    bool IsPro,
    bool AchievementsLocked,
    NextRewardCarrot NextReward);

public record UserAchievementDto(string AchievementId, DateTime EarnedAtUtc);

public record GamificationProTeaser(string Kind, bool Locked);

public record NextRewardCarrot(
    int NextLevel,
    string NextLevelTitle,
    int XpToNextLevel,
    GamificationProTeaser? ProTeaser);

public record GetGamificationProfileQuery(Guid UserId, bool ReconcileAchievements = true) : IRequest<Result<GamificationProfileResponse>>;

public class GetGamificationProfileQueryHandler(
    IGenericRepository<User> userRepository,
    IGenericRepository<UserAchievement> achievementRepository,
    IFeatureFlagService featureFlagService,
    IAchievementProgressService progressService,
    IGamificationService gamificationService) : IRequestHandler<GetGamificationProfileQuery, Result<GamificationProfileResponse>>
{
    public async Task<Result<GamificationProfileResponse>> Handle(GetGamificationProfileQuery request, CancellationToken cancellationToken)
    {
        var user = await userRepository.GetByIdAsync(request.UserId, cancellationToken);
        if (user is null)
            return Result.Failure<GamificationProfileResponse>(ErrorMessages.UserNotFound);

        var enabledFlags = await featureFlagService.GetEnabledKeysForUserAsync(request.UserId, cancellationToken);
        var unlocked = GamificationAccess.IsUnlocked(user, enabledFlags);
        if (!unlocked)
            return Result.PayGateFailure<GamificationProfileResponse>("Gamification is a Pro feature. Upgrade to unlock!");

        var reconciled = request.ReconcileAchievements
            ? await gamificationService.ReconcileFoundingAchievementsAsync(request.UserId, cancellationToken)
            : Array.Empty<string>();
        if (reconciled.Count > 0)
        {
            user = await userRepository.GetByIdAsync(request.UserId, cancellationToken);
            if (user is null)
                return Result.Failure<GamificationProfileResponse>(ErrorMessages.UserNotFound);
        }

        var currentLevel = LevelDefinitions.GetLevelForXp(user.TotalXp);
        var xpToNext = LevelDefinitions.GetXpToNextLevel(user.TotalXp);
        var nextLevelNumber = currentLevel.Level + 1;
        var nextLevelXpRequired = LevelDefinitions.XpRequiredForLevel(nextLevelNumber);

        var (earned, achievements) = await AchievementListBuilder.BuildAsync(
            user, achievementRepository, progressService, cancellationToken);
        var userAchievements = earned.Select(e => new UserAchievementDto(e.AchievementId, e.EarnedAtUtc)).ToList();

        var nextReward = new NextRewardCarrot(
            nextLevelNumber,
            LevelDefinitions.TitleForLevel(nextLevelNumber),
            xpToNext,
            null);

        var response = new GamificationProfileResponse(
            user.TotalXp,
            currentLevel.Level,
            currentLevel.Title,
            LevelDefinitions.TitleKeyForLevel(currentLevel.Level),
            currentLevel.XpRequired,
            nextLevelXpRequired,
            xpToNext,
            earned.Count,
            achievements.Count,
            achievements,
            userAchievements,
            user.CurrentStreak,
            user.LongestStreak,
            user.LastActiveDate,
            user.HasProAccess,
            false,
            nextReward);

        return Result.Success(response);
    }
}
