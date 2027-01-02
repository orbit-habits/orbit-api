using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Configuration;

namespace Orbit.Infrastructure.Services;

public class AuthSessionService(
    IGenericRepository<UserSession> userSessionRepository,
    IGenericRepository<UserSessionRefreshToken> refreshTokenRepository,
    IGenericRepository<User> userRepository,
    ITokenService tokenService,
    IUnitOfWork unitOfWork,
    IOptions<JwtSettings> jwtSettings, AuthValidationCache? validationCache = null) : IAuthSessionService
{

    private readonly JwtSettings _jwtSettings = jwtSettings.Value;

    private DateTime? GetRefreshExpiry(DateTime nowUtc) =>
        _jwtSettings.RefreshExpiryDays.HasValue
            ? nowUtc.AddDays(_jwtSettings.RefreshExpiryDays.Value)
            : null;

    public Task<Result<SessionTokens>> CreateSessionAsync(Guid userId, string email, CancellationToken cancellationToken = default)
        => unitOfWork.ExecuteInTransactionAsync(async token =>
    {
        await unitOfWork.AcquireUserRowLockAsync(userId, token);
        var owner = await userRepository.GetByIdAsync(userId, token);
        if (owner is null)
            return Result.Failure<SessionTokens>(ErrorMessages.InvalidSession);
        await userRepository.ReloadAsync(owner, token);
        if (owner.IsDeactivated)
            return Result.Failure<SessionTokens>(ErrorMessages.InvalidSession);
        var refreshToken = GenerateRefreshToken();
        var nowUtc = DateTime.UtcNow;
        var sessionResult = UserSession.Create(
            userId,
            HashToken(refreshToken),
            GetRefreshExpiry(nowUtc));

        if (sessionResult.IsFailure)
            return Result.Failure<SessionTokens>(sessionResult.Error, ErrorCodes.SessionCreationFailed);

        await userSessionRepository.AddAsync(sessionResult.Value, token);
        await unitOfWork.SaveChangesAsync(token);

        return Result.Success(new SessionTokens(
            tokenService.GenerateToken(userId, email, sessionResult.Value.Id),
            refreshToken)
        { SessionId = sessionResult.Value.Id });
    }, cancellationToken);

    /// <summary>
    /// Renews a session. The direct predecessor of the current token is a renewal whose answer got lost: it gets a new token,
    /// and the current token that its client never received goes to the history. Any other token of the history ends the session.
    /// A renewal that loses a race to another renewal of the same session gets a conflict, and the session stays alive.
    /// </summary>
    public async Task<Result<SessionTokens>> RefreshSessionAsync(string refreshToken, CancellationToken cancellationToken = default)
    {
        var nowUtc = DateTime.UtcNow;
        var tokenHash = HashToken(refreshToken);

        var session = await userSessionRepository.FindOneTrackedAsync(
            s => s.TokenHash == tokenHash,
            cancellationToken: cancellationToken);
        var lostAnswer = false;
        if (session is null)
        {
            session = await userSessionRepository.FindOneTrackedAsync(
                s => s.PreviousTokenHash == tokenHash,
                cancellationToken: cancellationToken);
            lostAnswer = session is not null;
        }

        if (session is null)
        {
            await RevokeSessionAsync(refreshToken, cancellationToken);
            return Result.Failure<SessionTokens>(ErrorMessages.InvalidSession);
        }

        if (!session.CanUse(nowUtc))
            return Result.Failure<SessionTokens>(ErrorMessages.InvalidSession);

        var user = await userRepository.GetByIdAsync(session.UserId, cancellationToken);
        if (user is null || user.IsDeactivated)
            return Result.Failure<SessionTokens>(ErrorMessages.InvalidSession);

        var newRefreshToken = GenerateRefreshToken();
        var newTokenHash = HashToken(newRefreshToken);
        var retiredToken = UserSessionRefreshToken.Create(session.Id, lostAnswer ? session.TokenHash : tokenHash).Value;
        var rotateResult = lostAnswer
            ? session.RecoverLostRotation(tokenHash, newTokenHash, GetRefreshExpiry(nowUtc), nowUtc)
            : session.Rotate(newTokenHash, GetRefreshExpiry(nowUtc), nowUtc);

        if (rotateResult.IsFailure)
            return Result.Failure<SessionTokens>(ErrorMessages.InvalidSession);

        try
        {
            await refreshTokenRepository.AddAsync(retiredToken, cancellationToken);
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            unitOfWork.DiscardChanges();
            return Result.Failure<SessionTokens>(ErrorMessages.ConcurrentUpdateConflict);
        }
        catch (DbUpdateException exception) when (DbUniqueViolation.IsUniqueViolation(exception))
        {
            unitOfWork.DiscardChanges();
            return Result.Failure<SessionTokens>(ErrorMessages.ConcurrentUpdateConflict);
        }

        return Result.Success(new SessionTokens(
            tokenService.GenerateToken(user.Id, user.Email, session.Id),
            newRefreshToken)
        { SessionId = session.Id });
    }

    public async Task<Result> RevokeSessionAsync(string refreshToken, CancellationToken cancellationToken = default)
    {
        var tokenHash = HashToken(refreshToken);
        try
        {
            return await ConcurrencyRetry.RunAsync(unitOfWork, async ct =>
            {
                var session = await userSessionRepository.FindOneTrackedAsync(
                    s => s.TokenHash == tokenHash,
                    cancellationToken: ct);

                var reused = session is null;
                if (session is null)
                {
                    var previousToken = await refreshTokenRepository.FindOneTrackedAsync(
                        token => token.TokenHash == tokenHash,
                        cancellationToken: ct);
                    if (previousToken is not null)
                        session = await userSessionRepository.GetByIdAsync(previousToken.UserSessionId, ct);
                }

                if (session is null)
                    return Result.Failure(ErrorMessages.InvalidSession);

                session.Revoke(DateTime.UtcNow);
                await unitOfWork.SaveChangesAsync(ct);
                validationCache?.InvalidateUser(session.UserId);
                return reused ? Result.Failure(ErrorMessages.InvalidSession) : Result.Success();
            }, cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            unitOfWork.ResetTracking();
            return Result.Failure(ErrorMessages.InvalidSession);
        }
    }

    public Task<Result> RevokeAllSessionsAsync(Guid userId, CancellationToken cancellationToken = default)
        => RevokeSessionsAsync(userId, null, false, cancellationToken);

    public Task<Result> RevokeSessionsFromAsync(Guid userId, Guid callerSessionId, bool keepCurrentSession, CancellationToken cancellationToken = default)
        => RevokeSessionsAsync(userId, callerSessionId, keepCurrentSession, cancellationToken);

    private Task<Result> RevokeSessionsAsync(Guid userId, Guid? callerSessionId, bool keepCurrentSession, CancellationToken cancellationToken)
        => unitOfWork.ExecuteInTransactionAsync(async token =>
    {
        if (userId == Guid.Empty)
            return Result.Failure(DomainErrors.UserIdRequired);

        await unitOfWork.AcquireUserRowLockAsync(userId, token);
        var keepSessionId = keepCurrentSession ? callerSessionId : null;

        try
        {
            return await ConcurrencyRetry.RunAsync(unitOfWork, async ct =>
            {
                var nowUtc = DateTime.UtcNow;
                if (callerSessionId is Guid caller && !await userSessionRepository.AnyAsync(
                    UserSession.Active(caller, userId, nowUtc), ct))
                    return Result.Failure(ErrorMessages.InvalidSession);

                var activeSessions = await userSessionRepository.FindTrackedAsync(
                    s => s.UserId == userId && s.RevokedAtUtc == null && s.Id != keepSessionId,
                    ct);

                if (activeSessions.Count == 0)
                    return Result.Success();

                foreach (var session in activeSessions)
                    session.Revoke(nowUtc);

                await unitOfWork.SaveChangesAsync(ct);
                validationCache?.InvalidateUser(userId);
                return Result.Success();
            }, token);
        }
        catch (DbUpdateConcurrencyException)
        {
            unitOfWork.ResetTracking();
            return Result.Failure(ErrorMessages.InvalidSession);
        }
    }, cancellationToken);

    public async Task<bool> HasSessionForTokenAsync(string refreshToken, CancellationToken cancellationToken = default)
    {
        var nowUtc = DateTime.UtcNow;
        var tokenHash = HashToken(refreshToken);
        return await userSessionRepository.AnyAsync(
            session => session.TokenHash == tokenHash
                && session.RevokedAtUtc == null
                && (session.ExpiresAtUtc == null || session.ExpiresAtUtc > nowUtc),
            cancellationToken);
    }

    public async Task<bool> IsSessionActiveAsync(Guid sessionId, Guid userId, CancellationToken cancellationToken = default)
    {
        var cacheKey = ("active-session", sessionId, userId);
        if (validationCache?.TryGet<ActiveSession>(cacheKey, out _) == true)
            return true;
        var epoch = validationCache?.Epoch ?? 0;
        var nowAtUtc = DateTime.UtcNow;
        var active = await userSessionRepository.ProjectAsync(
            UserSession.Active(sessionId, userId, nowAtUtc),
            query => query.Select(session => new ActiveSession(session.ExpiresAtUtc)), cancellationToken);
        if (active.Count == 1)
            validationCache?.Set(cacheKey, userId, active[0], epoch, session: true, active[0].ExpiresAtUtc);
        return active.Count == 1;
    }

    private sealed record ActiveSession(DateTime? ExpiresAtUtc);

    private static string GenerateRefreshToken()
    {
        return Convert.ToHexString(RandomNumberGenerator.GetBytes(64));
    }

    private static string HashToken(string token)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    }
}
