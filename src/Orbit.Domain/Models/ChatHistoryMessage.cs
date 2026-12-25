namespace Orbit.Domain.Models;

public record ChatHistoryMessage(string Role, string Content)
{
    /// <summary>The place of the message in its stored conversation, from 1. Zero when the app sent the message itself.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int Order { get; init; }
    /// <summary>What the server told the model right before this message.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? News { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public byte[]? ImageData { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ImageMimeType { get; init; }

    public const string UserRole = "user";
    public const string AssistantRole = "assistant";
    public const string LegacyAssistantRole = "ai";

    public static bool IsSupportedRole(string? role) =>
        NormalizeRole(role) is not null;

    public static string? NormalizeRole(string? role)
    {
        if (string.Equals(role, UserRole, StringComparison.OrdinalIgnoreCase))
            return UserRole;

        if (string.Equals(role, AssistantRole, StringComparison.OrdinalIgnoreCase))
            return AssistantRole;

        if (string.Equals(role, LegacyAssistantRole, StringComparison.OrdinalIgnoreCase))
            return AssistantRole;

        return null;
    }
}
