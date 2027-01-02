namespace Orbit.Domain.Models;

public record SessionTokens(string AccessToken, string RefreshToken)
{
    public Guid SessionId { get; init; }
}
