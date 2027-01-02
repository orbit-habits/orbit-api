using MediatR;
using Orbit.Application.ApiKeys.Commands;
using Orbit.Application.Auth.Commands;
using Orbit.Application.Common;
using Orbit.Application.Notifications.Commands;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Api.Authentication;

/// <summary>
/// Push registrations, desktop codes and API keys outlive the originating request. Serialize their creation
/// with logout and check the stored credential after taking the same account lock.
/// </summary>
internal sealed class DeviceAccessAuthorization(
    IHttpContextAccessor accessor,
    IUnitOfWork unitOfWork,
    IGenericRepository<UserSession> sessions,
    IGenericRepository<ApiKey> keys) : IPipelineBehavior<SubscribePushCommand, Result>,
    IPipelineBehavior<CreateDesktopHandoffCommand, Result<DesktopHandoffResponse>>,
    IPipelineBehavior<CreateApiKeyCommand, Result<CreateApiKeyResponse>>
{
    public Task<Result> Handle(SubscribePushCommand request, RequestHandlerDelegate<Result> next, CancellationToken cancellationToken)
        => AuthorizeAsync(request.UserId, next, () => Result.Failure(ErrorMessages.InvalidSession), cancellationToken);

    public Task<Result<DesktopHandoffResponse>> Handle(CreateDesktopHandoffCommand request,
        RequestHandlerDelegate<Result<DesktopHandoffResponse>> next, CancellationToken cancellationToken)
        => AuthorizeAsync(request.UserId, next, () => Result.Failure<DesktopHandoffResponse>(ErrorMessages.InvalidSession), cancellationToken);

    public Task<Result<CreateApiKeyResponse>> Handle(CreateApiKeyCommand request,
        RequestHandlerDelegate<Result<CreateApiKeyResponse>> next, CancellationToken cancellationToken)
        => AuthorizeAsync(request.UserId, next, () => Result.Failure<CreateApiKeyResponse>(ErrorMessages.InvalidSession), cancellationToken);

    private Task<T> AuthorizeAsync<T>(Guid userId, RequestHandlerDelegate<T> next, Func<T> denied, CancellationToken cancellationToken)
        => unitOfWork.ExecuteInTransactionAsync(async token =>
        {
            await unitOfWork.AcquireUserRowLockAsync(userId, token);
            if (!await IsActiveAsync(userId, token))
                return denied();

            return await next(token);
        }, cancellationToken);

    private Task<bool> IsActiveAsync(Guid userId, CancellationToken token)
    {
        var principal = accessor.HttpContext?.User;
        var now = DateTime.UtcNow;
        if (Guid.TryParse(principal?.FindFirst("orbit_session_id")?.Value, out var sessionId))
            return sessions.AnyAsync(UserSession.Active(sessionId, userId, now), token);

        if (Guid.TryParse(principal?.FindFirst("api_key_id")?.Value, out var keyId))
            return keys.AnyAsync(k => k.Id == keyId && k.UserId == userId && !k.IsRevoked
                && (k.ExpiresAtUtc == null || k.ExpiresAtUtc > now), token);

        return Task.FromResult(false);
    }
}
