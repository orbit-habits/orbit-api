using MediatR;
using Orbit.Domain.Common;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Gamification.Commands;

public record GrantCleanDayAchievementCommand(Guid UserId) : IRequest<Result>;

public class GrantCleanDayAchievementCommandHandler(IGamificationService gamificationService)
    : IRequestHandler<GrantCleanDayAchievementCommand, Result>
{
    public async Task<Result> Handle(GrantCleanDayAchievementCommand request, CancellationToken cancellationToken)
    {
        await gamificationService.ReconcileCleanDayAchievementAsync(request.UserId, cancellationToken);
        return Result.Success();
    }
}
