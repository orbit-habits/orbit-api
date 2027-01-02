using System.Linq.Expressions;
using Orbit.Domain.Common;

namespace Orbit.Domain.Entities;

public class UserSession : Entity
{
    public User? User { get; private set; }
    public Guid UserId { get; private set; }
    public string TokenHash { get; private set; } = null!;

    /// <summary>
    /// The hash of the token that the current token replaced. A client whose renewal answer got lost still holds it.
    /// </summary>
    public string? PreviousTokenHash { get; private set; }
    public DateTime? ExpiresAtUtc { get; private set; }
    public DateTime CreatedAtUtc { get; private set; }
    public DateTime LastUsedAtUtc { get; private set; }
    public DateTime? RevokedAtUtc { get; private set; }

    private UserSession() { }

    public static Result<UserSession> Create(Guid userId, string tokenHash, DateTime? expiresAtUtc)
    {
        if (userId == Guid.Empty)
            return Result.Failure<UserSession>(DomainErrors.UserIdRequired);

        if (string.IsNullOrWhiteSpace(tokenHash))
            return Result.Failure<UserSession>(DomainErrors.TokenHashRequired);

        return Result.Success(new UserSession
        {
            UserId = userId,
            TokenHash = tokenHash,
            ExpiresAtUtc = expiresAtUtc,
            CreatedAtUtc = DateTime.UtcNow,
            LastUsedAtUtc = DateTime.UtcNow
        });
    }

    public static Expression<Func<UserSession, bool>> Active(Guid sessionId, Guid userId, DateTime nowUtc) =>
        session => session.Id == sessionId && session.UserId == userId
            && session.User != null && !session.User.IsDeactivated && session.RevokedAtUtc == null
            && (session.ExpiresAtUtc == null || session.ExpiresAtUtc > nowUtc);

    public bool CanUse(DateTime nowUtc) =>
        RevokedAtUtc is null &&
        (!ExpiresAtUtc.HasValue || ExpiresAtUtc.Value > nowUtc);

    public Result Rotate(string newTokenHash, DateTime? newExpiresAtUtc, DateTime usedAtUtc)
    {
        if (string.IsNullOrWhiteSpace(newTokenHash))
            return Result.Failure(DomainErrors.TokenHashRequired);

        if (!CanUse(usedAtUtc))
            return Result.Failure(DomainErrors.SessionNotActive);

        PreviousTokenHash = TokenHash;
        TokenHash = newTokenHash;
        ExpiresAtUtc = newExpiresAtUtc;
        LastUsedAtUtc = usedAtUtc;
        return Result.Success();
    }

    /// <summary>
    /// Replaces a current token that its client never received, after that client presents the predecessor again.
    /// The predecessor stays the predecessor, so a client that loses several answers in a row still recovers.
    /// </summary>
    public Result RecoverLostRotation(string presentedTokenHash, string newTokenHash, DateTime? newExpiresAtUtc, DateTime usedAtUtc)
    {
        if (string.IsNullOrWhiteSpace(newTokenHash))
            return Result.Failure(DomainErrors.TokenHashRequired);

        if (!CanUse(usedAtUtc) || PreviousTokenHash is null || PreviousTokenHash != presentedTokenHash)
            return Result.Failure(DomainErrors.SessionNotActive);

        TokenHash = newTokenHash;
        ExpiresAtUtc = newExpiresAtUtc;
        LastUsedAtUtc = usedAtUtc;
        return Result.Success();
    }

    public void Revoke(DateTime revokedAtUtc)
    {
        RevokedAtUtc ??= revokedAtUtc;
    }
}
