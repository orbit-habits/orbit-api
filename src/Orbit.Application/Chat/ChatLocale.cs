using System.Diagnostics.CodeAnalysis;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat;

[SuppressMessage("ApiDesign", "RS0030:Do not use banned APIs", Justification = "ChatLocale is the resolver that each other reader calls.")]
internal static class ChatLocale
{
    public static string? Resolve(AgentClientContext? client, string? profileLanguage) =>
        string.IsNullOrWhiteSpace(client?.Locale) ? profileLanguage : client.Locale;

    /// <summary>The same value as <see cref="Resolve"/>. It reads the profile language only for a blank client locale.</summary>
    public static async Task<string?> ResolveAsync(AgentClientContext? client, Func<Task<string?>> profileLanguage) =>
        Resolve(client, string.IsNullOrWhiteSpace(client?.Locale) ? await profileLanguage() : null);
}
