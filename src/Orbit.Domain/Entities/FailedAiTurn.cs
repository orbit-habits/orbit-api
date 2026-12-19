using Orbit.Domain.Common;

namespace Orbit.Domain.Entities;

/// <summary>
/// A chat turn of a named account that failed, kept so that it can become an eval case. It holds the words and habits of
/// the account, so it is encrypted at rest and lives for <see cref="Retention"/> at most.
/// </summary>
public sealed class FailedAiTurn : Entity
{
    public static readonly TimeSpan Retention = TimeSpan.FromDays(30);

    public Guid UserId { get; private set; }
    public string Message { get; private set; } = "";
    public string? Locale { get; private set; }
    public string ErrorCodes { get; private set; } = "";
    public string? ApiCommit { get; private set; }
    public string? RequestId { get; private set; }
    public string HabitsJson { get; private set; } = "";
    public DateTime CreatedAtUtc { get; private set; }

    private FailedAiTurn() { }

    public static FailedAiTurn Create(Guid userId, string message, string? locale, IEnumerable<string> errorCodes,
        string? apiCommit, string? requestId, string habitsJson, DateTime createdAtUtc)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(userId, Guid.Empty);
        ArgumentNullException.ThrowIfNull(message);
        ArgumentException.ThrowIfNullOrWhiteSpace(habitsJson);
        return new FailedAiTurn
        {
            UserId = userId,
            Message = message,
            Locale = locale,
            ErrorCodes = string.Join(',', errorCodes),
            ApiCommit = apiCommit,
            RequestId = requestId,
            HabitsJson = habitsJson,
            CreatedAtUtc = createdAtUtc
        };
    }
}
