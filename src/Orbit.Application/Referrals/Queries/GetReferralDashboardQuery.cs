using MediatR;
using Microsoft.Extensions.Options;
using Orbit.Application.Common;
using Orbit.Application.Referrals.Commands;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Referrals.Queries;

public record ReferralDashboardResponse(
    string Code,
    string Link,
    ReferralStatsResponse Stats);

public record GetReferralDashboardQuery(Guid UserId, bool CreateCodeIfMissing = true) : IRequest<Result<ReferralDashboardResponse>>;

public class GetReferralDashboardQueryHandler(
    IGenericRepository<User> userRepository,
    IGenericRepository<Referral> referralRepository,
    IAppConfigService appConfigService,
    IOptions<FrontendSettings> frontendSettings,
    IMediator mediator) : IRequestHandler<GetReferralDashboardQuery, Result<ReferralDashboardResponse>>
{
    public async Task<Result<ReferralDashboardResponse>> Handle(GetReferralDashboardQuery request, CancellationToken cancellationToken)
    {
        Result<string>? createdCode = null;
        if (request.CreateCodeIfMissing)
        {
            createdCode = await mediator.Send(new GetOrCreateReferralCodeCommand(request.UserId), cancellationToken);
            if (createdCode.IsFailure) return createdCode.PropagateError<ReferralDashboardResponse>();
        }
        var user = await userRepository.GetByIdAsync(request.UserId, cancellationToken);
        if (user is null) return Result.Failure<ReferralDashboardResponse>(ErrorMessages.UserNotFound);
        var code = createdCode?.Value ?? user.ReferralCode ?? string.Empty;
        var link = code.Length == 0 ? string.Empty : $"{frontendSettings.Value.BaseUrl}/r/{code}";

        var stats = await ReferralStatsBuilder.BuildAsync(
            user, link, referralRepository, appConfigService, cancellationToken);

        return Result.Success(new ReferralDashboardResponse(code, link, stats));
    }
}
