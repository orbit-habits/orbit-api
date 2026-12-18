using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Auth.Commands;

/// <summary>
/// Builds the same candidate and performs the same write and read for every authenticated email.
/// This removes registration-dependent request work; it does not promise exact constant time.
/// A temporary domain adds one read, because only an account that exists may keep signing in with it.
/// </summary>
internal static class AuthUserProvisioning
{
    public static async Task<Result<User>> FindOrCreateUserAsync(
        IAuthUserStore userStore,
        string email,
        string name,
        string language,
        CancellationToken cancellationToken,
        string? referralCode = null,
        bool allowDisposableEmail = false)
    {
        var createResult = User.Create(name, email);
        if (createResult.IsFailure)
            return createResult.PropagateError<User>();

        var candidate = createResult.Value;
        if (!allowDisposableEmail && await userStore.RefusesNewAccountAsync(candidate.Email, cancellationToken))
            return Result.Failure<User>(ErrorMessages.DisposableEmail);

        candidate.SetLanguage(language);
        candidate.BeginSignup(language, referralCode);
        var user = await userStore.UpsertAsync(candidate, cancellationToken);
        return Result.Success(user);
    }
}
