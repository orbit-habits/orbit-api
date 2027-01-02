using MediatR;
using Orbit.Application.Common;
using Orbit.Application.Notifications.Commands;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Api.Authentication;

/// <summary>
/// A registration can outlive the authentication of its HTTP request. Serialize its write
/// with logout and check the stored credential after taking the same account lock.
/// </summary>
internal sealed class PushRegistrationAuthorization(
    IHttpContextAccessor accessor,
    IUnitOfWork unitOfWork,
    IGenericRepository<UserSession> sessions,
    IGenericRepository<ApiKey> keys) : IPipelineBehavior<SubscribePushCommand, Result>
{
    public Task<Result> Handle(SubscribePushCommand request, RequestHandlerDelegate<Result> next, CancellationToken cancellationToken)
        => unitOfWork.ExecuteInTransactionAsync(async token =>
        {
            await unitOfWork.AcquireUserRowLockAsync(request.UserId, token);
            if (!await IsActiveAsync(request.UserId, token))
                return Result.Failure(ErrorMessages.InvalidSession);

            return await next(token);
        }, cancellationToken);

    private Task<bool> IsActiveAsync(Guid userId, CancellationToken token)
    {
        var principal = accessor.HttpContext?.User;
        var now = DateTime.UtcNow;
        if (Guid.TryParse(principal?.FindFirst("orbit_session_id")?.Value, out var sessionId))
            return sessions.AnyAsync(s => s.Id == sessionId && s.UserId == userId
                && s.User != null && !s.User.IsDeactivated && s.RevokedAtUtc == null
                && (s.ExpiresAtUtc == null || s.ExpiresAtUtc > now), token);

        if (Guid.TryParse(principal?.FindFirst("api_key_id")?.Value, out var keyId))
            return keys.AnyAsync(k => k.Id == keyId && k.UserId == userId && !k.IsRevoked
                && (k.ExpiresAtUtc == null || k.ExpiresAtUtc > now), token);

        return Task.FromResult(false);
    }
}
