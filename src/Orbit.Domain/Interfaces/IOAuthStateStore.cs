namespace Orbit.Domain.Interfaces;

public interface IOAuthStateStore
{
    Task<bool> IsGrantActiveAsync(Guid userId, Guid sessionId, DateTime oldestGrantUtc, CancellationToken cancellationToken);
    bool Put(string secret, string kind, string payload, DateTime expiresAtUtc, int? capacity = null, string? partitionKey = null, int? partitionCapacity = null);
    string? Read(string secret, string kind, DateTime nowAtUtc);
    OAuthStateSnapshot? ReadState(string secret, string kind, DateTime nowAtUtc);
    string? Take(string secret, string kind, DateTime nowAtUtc);
}

public sealed record OAuthStateSnapshot(string Payload, bool IsConsumed);
