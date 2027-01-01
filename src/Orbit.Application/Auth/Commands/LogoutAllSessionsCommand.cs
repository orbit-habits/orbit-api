using MediatR;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Auth.Commands;

public record LogoutAllSessionsCommand(Guid UserId, Guid? KeepSessionId = null, string? KeepPushEndpoint = null) : IRequest<Result>;

public class LogoutAllSessionsCommandHandler(IAuthSessionService authSessionService,
    IGenericRepository<ApiKey> apiKeyRepository, IGenericRepository<PushSubscription> subscriptions, IUnitOfWork unitOfWork)
    : IRequestHandler<LogoutAllSessionsCommand, Result>
{
    public Task<Result> Handle(LogoutAllSessionsCommand request, CancellationToken cancellationToken)
        => unitOfWork.ExecuteInTransactionAsync(async token =>
    {
        var result = request.KeepSessionId is Guid sessionId
            ? await authSessionService.RevokeOtherSessionsAsync(request.UserId, sessionId, token)
            : await authSessionService.RevokeAllSessionsAsync(request.UserId, token);
        if (result.IsFailure)
            return result;
        await subscriptions.DeleteAsync(
            push => push.UserId == request.UserId && push.Endpoint != request.KeepPushEndpoint, token);
        foreach (var key in await apiKeyRepository.FindTrackedAsync(
            key => key.UserId == request.UserId && key.OAuthFamilyId != null && !key.IsRevoked, token))
            key.Revoke();
        await unitOfWork.SaveChangesAsync(token);
        return Result.Success();
    }, cancellationToken);
}
