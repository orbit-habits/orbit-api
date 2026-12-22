namespace Orbit.Application.Marketing;

/// <summary>
/// Tells a complete HTML document from a fragment. A complete document is sent as it is, so it must
/// carry its own footer and the <see cref="UnsubscribePlaceholder"/> where the unsubscribe link goes.
/// </summary>
public static class MarketingBody
{
    public const string UnsubscribePlaceholder = "{{unsubscribe}}";

    public static bool IsCompleteDocument(string? html)
    {
        if (string.IsNullOrWhiteSpace(html))
            return false;

        var trimmed = html.AsSpan().TrimStart('\uFEFF').TrimStart();
        var startsLikeDocument = trimmed.StartsWith("<!doctype", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("<html", StringComparison.OrdinalIgnoreCase);
        return startsLikeDocument && html.Contains("</html>", StringComparison.OrdinalIgnoreCase);
    }

    public static bool HasUnsubscribePlaceholder(string html) =>
        html.Contains(UnsubscribePlaceholder, StringComparison.Ordinal);

    public static bool HasRequiredUnsubscribePlaceholder(string? html) =>
        !IsCompleteDocument(html) || HasUnsubscribePlaceholder(html!);
}
