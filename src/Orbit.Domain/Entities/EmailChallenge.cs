using System.Security.Cryptography;
using Orbit.Domain.Common;

namespace Orbit.Domain.Entities;

public sealed class EmailChallenge : Entity
{
    /// <summary>The wrong tries that one code takes before it is dead and the person asks for another.</summary>
    public const int MaxCodeAttempts = 3;
    /// <summary>The wrong tries of all codes of one address within <see cref="AttemptWindow"/>. 10 each hour is 240 a day.</summary>
    public const int MaxWindowAttempts = 10;
    public static readonly TimeSpan AttemptWindow = TimeSpan.FromHours(1);

    public string Operation { get; private set; } = string.Empty;
    public string Subject { get; private set; } = string.Empty;
    public byte[] CodeHash { get; private set; } = [];
    /// <summary>The wrong tries of the address in the window that ends at <see cref="AttemptWindowEndsAtUtc"/>.</summary>
    public int Attempts { get; private set; }
    public DateTime AttemptWindowEndsAtUtc { get; private set; }
    /// <summary>The wrong tries of the code that the last <see cref="Issue"/> gave.</summary>
    public int CodeAttempts { get; private set; }
    public DateTime IssuedAtUtc { get; private set; }
    public DateTime ExpiresAtUtc { get; private set; }
    public bool Consumed { get; private set; }

    private EmailChallenge() { }

    public static EmailChallenge Create(string operation, string subject, byte[] hash, DateTime nowAtUtc, TimeSpan lifetime)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);
        if (operation.Length > 64 || subject.Length > 320)
            throw new ArgumentException("Challenge keys exceed their storage limits.");
        if (hash.Length != 32 || lifetime <= TimeSpan.Zero)
            throw new ArgumentException("A challenge requires a SHA-256 hash and a positive lifetime.");
        var challenge = new EmailChallenge { Operation = operation, Subject = subject };
        challenge.Issue(hash, nowAtUtc, lifetime);
        return challenge;
    }

    public void Issue(byte[] hash, DateTime nowAtUtc, TimeSpan lifetime)
    {
        if (hash.Length != 32 || lifetime <= TimeSpan.Zero)
            throw new ArgumentException("A challenge requires a SHA-256 hash and a positive lifetime.");
        if (nowAtUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("Challenge instants must use UTC.", nameof(nowAtUtc));
        CodeHash = hash.ToArray();
        IssuedAtUtc = nowAtUtc;
        ExpiresAtUtc = nowAtUtc.Add(lifetime);
        Consumed = false;
        CodeAttempts = 0;
    }

    public bool IsLocked(DateTime nowAtUtc) => AttemptWindowEndsAtUtc > nowAtUtc && Attempts >= MaxWindowAttempts;

    /// <summary>The time until the window of wrong tries ends, or zero when no lock holds.</summary>
    public TimeSpan LockRemaining(DateTime nowAtUtc) => IsLocked(nowAtUtc) ? AttemptWindowEndsAtUtc - nowAtUtc : TimeSpan.Zero;

    public bool IsSpent => CodeAttempts >= MaxCodeAttempts;

    public bool Matches(byte[] hash) => CryptographicOperations.FixedTimeEquals(CodeHash, hash);

    public void RecordFailedAttempt(DateTime nowAtUtc)
    {
        if (nowAtUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("Challenge instants must use UTC.", nameof(nowAtUtc));
        if (AttemptWindowEndsAtUtc <= nowAtUtc)
        {
            Attempts = 0;
            AttemptWindowEndsAtUtc = nowAtUtc.Add(AttemptWindow);
        }
        Attempts++;
        CodeAttempts++;
    }

    /// <summary>A correct code clears the tries of the code and of the window.</summary>
    public void ClearAttempts(DateTime nowAtUtc)
    {
        Attempts = 0;
        CodeAttempts = 0;
        AttemptWindowEndsAtUtc = nowAtUtc;
    }

    public void Consume() => Consumed = true;
}
