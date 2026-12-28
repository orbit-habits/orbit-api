using System.Text.Json.Serialization;
using Orbit.Application.Common;

namespace Orbit.Api.Middleware;

public sealed record ErrorResponse(
    [property: JsonPropertyName("error")] string Error,
    [property: JsonPropertyName("errorCode")] string? ErrorCode)
{
    [JsonIgnore]
    public IReadOnlyList<object?> Args { get; init; } = Array.Empty<object?>();

    /// <summary>The seconds until the email code of the address works again, after too many wrong codes.</summary>
    [JsonPropertyName(ErrorFieldNames.RetryAfterSeconds)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? RetryAfterSeconds { get; init; }

    /// <summary>The wrong tries that the last code still takes. Zero means the code is dead and the person asks for another.</summary>
    [JsonPropertyName(ErrorFieldNames.AttemptsLeft)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? AttemptsLeft { get; init; }

    public static ErrorResponse From(string error, string? errorCode, IReadOnlyList<object?> args, IReadOnlyDictionary<string, int>? fields) =>
        new(error, errorCode)
        {
            Args = args,
            RetryAfterSeconds = fields is not null && fields.TryGetValue(ErrorFieldNames.RetryAfterSeconds, out var seconds) ? seconds : null,
            AttemptsLeft = fields is not null && fields.TryGetValue(ErrorFieldNames.AttemptsLeft, out var left) ? left : null,
        };
}
