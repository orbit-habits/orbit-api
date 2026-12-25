using System.Text.Json;

namespace Orbit.Application.Chat;

/// <summary>
/// The text that the moderation service reads: the plain words of the person. A JSON text writes "viol\u00E3o" for "violão",
/// and the service then reads "viol" and refuses a person who wants to play the guitar.
/// </summary>
internal static class ModerationText
{
    public static string Of(IEnumerable<string?> texts) => string.Join('\n', texts.Where(text => !string.IsNullOrWhiteSpace(text)));

    /// <summary>Each text value of an object, at each level, and then the other words.</summary>
    public static string Of(JsonElement value, string? text) => Of([.. Values(value), text]);

    private static IEnumerable<string?> Values(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => [value.GetString()],
        JsonValueKind.Array => value.EnumerateArray().SelectMany(Values),
        JsonValueKind.Object => value.EnumerateObject().SelectMany(property => Values(property.Value)),
        _ => []
    };
}
