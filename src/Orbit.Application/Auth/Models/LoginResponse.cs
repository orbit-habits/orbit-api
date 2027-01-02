namespace Orbit.Application.Auth.Queries;

public record LoginResponse(
    Guid UserId,
    string Token,
    string Name,
    string Email,
    bool WasReactivated = false,
    string? RefreshToken = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public Guid SessionId { get; init; }
}
