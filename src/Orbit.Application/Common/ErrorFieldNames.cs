namespace Orbit.Application.Common;

/// <summary>The names of the numbers that an error body carries beside its message.</summary>
public static class ErrorFieldNames
{
    public const string RetryAfterSeconds = "retryAfterSeconds";
    public const string AttemptsLeft = "attemptsLeft";
}
