using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Orbit.Api.Extensions;
using Orbit.Application.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Api.Middleware;

/// <summary>
/// The language a response should speak, for the one request in front of it.
/// </summary>
internal interface IRequestLanguageResolver
{
    ValueTask<bool> IsPortugueseAsync(HttpContext context, CancellationToken cancellationToken);
}

internal sealed partial class RequestLanguageResolver(
    IGenericRepository<User> userRepository,
    ILogger<RequestLanguageResolver> logger) : IRequestLanguageResolver
{
    private static readonly object FallbackLoggedKey = new();

    public async ValueTask<bool> IsPortugueseAsync(HttpContext context, CancellationToken cancellationToken)
    {
        if (ChatErrorLocalization.PreferredLocale(context) is { } chatLocale)
            return LocaleHelper.IsPortuguese(chatLocale);
        var storedLanguage = await GetStoredLanguageAsync(context, cancellationToken);

        return storedLanguage is not null
            ? LocaleHelper.IsPortuguese(storedLanguage)
            : LocaleHelper.IsPortugueseAcceptLanguage(context.Request.Headers.AcceptLanguage.ToString());
    }

    private async ValueTask<string?> GetStoredLanguageAsync(HttpContext context, CancellationToken cancellationToken)
    {
        if (context.User.Identity?.IsAuthenticated != true)
            return null;

        if (!Guid.TryParse(context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value, out var userId))
            return null;

        if (context.Items.ContainsKey(FallbackLoggedKey))
            return null;

        try
        {
            var user = await userRepository.GetByIdAsync(userId, cancellationToken);
            return string.IsNullOrWhiteSpace(user?.Language) ? null : user.Language;
        }
        catch (Exception exception) when (IsTransientDatabaseFailure(exception)
            && !cancellationToken.IsCancellationRequested
            && !context.RequestAborted.IsCancellationRequested)
        {
            if (context.Items.TryAdd(FallbackLoggedKey, null))
                LogStoredLanguageFallback(logger, userId, context.GetRequestId(), exception);

            return null;
        }
    }

    private static bool IsTransientDatabaseFailure(Exception exception) =>
        exception is RetryLimitExceededException or NpgsqlException { IsTransient: true };

    [LoggerMessage(
        EventId = 1,
        Level = LogLevel.Warning,
        Message = "Stored language lookup failed transiently for user {UserId}; falling back to Accept-Language. RequestId={RequestId}")]
    private static partial void LogStoredLanguageFallback(
        ILogger logger,
        Guid userId,
        string requestId,
        Exception exception);
}
