using MediatR;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Auth.Commands;

public record LogoutAllSessionsCommand(Guid UserId, Guid CallerSessionId, bool KeepCurrentSession = false, string? KeepPushEndpoint = null) : IRequest<Result>;

public class LogoutAllSessionsCommandHandler(IAuthSessionService authSessionService,
    IGenericRepository<ApiKey> apiKeyRepository, IGenericRepository<PushSubscription> subscriptions,
    IGenericRepository<DesktopHandoff> handoffs, IGenericRepository<User> users, IUnitOfWork unitOfWork)
    : IRequestHandler<LogoutAllSessionsCommand, Result>
{
    public Task<Result> Handle(LogoutAllSessionsCommand request, CancellationToken cancellationToken)
        => unitOfWork.ExecuteInTransactionAsync(async token =>
    {
        var result = await authSessionService.RevokeSessionsFromAsync(
            request.UserId, request.CallerSessionId, request.KeepCurrentSession, token);
        if (result.IsFailure)
            return result;
        await handoffs.DeleteAsync(handoff => handoff.UserId == request.UserId, token);
        var owner = await users.GetByIdAsync(request.UserId, token);
        owner!.RevokeReminderActions();
        await subscriptions.DeleteAsync(
            push => push.UserId == request.UserId && push.Endpoint != request.KeepPushEndpoint, token);
        await unitOfWork.AcquireAdvisoryLockAsync($"oauth-keys:{request.UserId}", token);
        foreach (var key in await apiKeyRepository.FindTrackedAsync(
            key => key.UserId == request.UserId && key.OAuthFamilyId != null && !key.IsRevoked, token))
            key.Revoke();
        await unitOfWork.SaveChangesAsync(token);
        return Result.Success();
    }, cancellationToken);
}
