using MediatR;
using Microsoft.Extensions.Options;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Referrals.Queries;

public record ReferralStatsResponse(
    string? ReferralCode,
    string? ReferralLink,
    int SuccessfulReferrals,
    int PendingReferrals,
    int MaxReferrals,
    string RewardType,
    int DiscountPercent,
    int ProDaysPerReferral = 0);

public record GetReferralStatsQuery(Guid UserId) : IRequest<Result<ReferralStatsResponse>>;

public class GetReferralStatsQueryHandler(
    IGenericRepository<User> userRepository,
    IGenericRepository<Referral> referralRepository,
    IAppConfigService appConfigService,
    IOptions<FrontendSettings> frontendSettings) : IRequestHandler<GetReferralStatsQuery, Result<ReferralStatsResponse>>
{
    public async Task<Result<ReferralStatsResponse>> Handle(GetReferralStatsQuery request, CancellationToken cancellationToken)
    {
        var user = await userRepository.GetByIdAsync(request.UserId, cancellationToken);
        if (user is null)
            return Result.Failure<ReferralStatsResponse>(ErrorMessages.UserNotFound);

        var referralLink = user.ReferralCode is not null
            ? $"{frontendSettings.Value.BaseUrl}/r/{user.ReferralCode}"
            : null;

        return Result.Success(await ReferralStatsBuilder.BuildAsync(
            user, referralLink, referralRepository, appConfigService, cancellationToken));
    }
}

internal static class ReferralStatsBuilder
{
    public static async Task<ReferralStatsResponse> BuildAsync(
        User user,
        string? link,
        IGenericRepository<Referral> referralRepository,
        IAppConfigService appConfigService,
        CancellationToken cancellationToken)
    {
        var referrals = await referralRepository.FindAsync(
            r => r.ReferrerId == user.Id,
            cancellationToken: cancellationToken);

        var maxReferrals = await appConfigService.GetAsync(
            "MaxReferrals", AppConstants.DefaultMaxReferrals, cancellationToken);

        return new ReferralStatsResponse(
            user.ReferralCode,
            link,
            referrals.Count(r => r.Status is ReferralStatus.Completed or ReferralStatus.Rewarded),
            referrals.Count(r => r.Status == ReferralStatus.Pending),
            maxReferrals,
            user.HasActivePaidSubscription ? "discount" : "pro_days",
            AppConstants.ReferralDiscountPercent,
            AppConstants.ReferralBonusProDays);
    }
}
