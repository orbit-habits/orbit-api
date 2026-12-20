namespace Orbit.Api.OAuth;

/// <summary>The closed set of <c>google_error</c> query values that OAuth sign-in redirects carry to the authorize page.</summary>
public enum GoogleSignInError
{
    Cancelled,
    Failed,
    Unavailable,
    DisposableEmail
}

/// <summary>Maps each <see cref="GoogleSignInError"/> member to and from its <c>google_error</c> wire query value.</summary>
public static class GoogleSignInErrorWire
{
    public static string ToWireValue(this GoogleSignInError error) => error switch
    {
        GoogleSignInError.Cancelled => "cancelled",
        GoogleSignInError.Failed => "failed",
        GoogleSignInError.Unavailable => "unavailable",
        GoogleSignInError.DisposableEmail => "disposable_email"
    };

    public static GoogleSignInError? Parse(string? wireValue) => wireValue switch
    {
        "cancelled" => GoogleSignInError.Cancelled,
        "failed" => GoogleSignInError.Failed,
        "unavailable" => GoogleSignInError.Unavailable,
        "disposable_email" => GoogleSignInError.DisposableEmail,
        _ => null
    };
}
