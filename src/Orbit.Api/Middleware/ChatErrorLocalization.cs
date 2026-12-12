using System.Diagnostics.CodeAnalysis;
using Orbit.Application.Chat.Models;
using Orbit.Application.Common;
using Orbit.Domain.Models;

namespace Orbit.Api.Middleware;

internal static class ChatErrorLocalization
{
    private static readonly object LocaleKey = new();

    [SuppressMessage("ApiDesign", "RS0030:Do not use banned APIs", Justification = "A blank locale is correct here, because RequestLanguageResolver then reads the stored profile language.")]
    public static void SetLocale(HttpContext context, AgentClientContext? client)
    {
        if (!string.IsNullOrWhiteSpace(client?.Locale)) context.Items[LocaleKey] = client.Locale;
    }

    public static string? PreferredLocale(HttpContext context) => context.Items[LocaleKey] as string;

    public static async Task<string> MessageAsync(HttpContext context, string? code, string fallback,
        IReadOnlyList<object?>? args = null)
    {
        var locale = PreferredLocale(context);
        var resolver = context.RequestServices?.GetService<IRequestLanguageResolver>();
        if (locale is null && resolver is null && string.IsNullOrWhiteSpace(context.Request.Headers.AcceptLanguage))
            return fallback;
        var portuguese = locale is not null ? LocaleHelper.IsPortuguese(locale)
            : resolver is not null ? await resolver.IsPortugueseAsync(context, context.RequestAborted)
                : LocaleHelper.IsPortugueseAcceptLanguage(context.Request.Headers.AcceptLanguage);
        return ErrorCopy.TryResolve(code, portuguese, args ?? [], out var message) ? message : fallback;
    }

    public static async Task<ChatStreamEvent> FailureAsync(HttpContext context, int status, string? code,
        string fallback, IReadOnlyList<object?>? args = null) =>
        ChatStreamEvent.Failure(status, await MessageAsync(context, code, fallback, args), code);
}
