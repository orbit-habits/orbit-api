using System.Net;
using System.Text.RegularExpressions;

namespace Orbit.Infrastructure.Email;

/// <summary>
/// Makes the plain text part of a marketing email from its final HTML. It drops the head (title and
/// style), scripts, comments and hidden blocks such as the preview text, so none of them leaks into
/// the text. A link shows its address after its label and an image shows its alt text.
/// </summary>
internal static partial class EmailPlainText
{
    [GeneratedRegex(@"<head\b.*?</head>|<(style|script|title)\b.*?</\1>|<!--.*?-->", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex NonContent();

    [GeneratedRegex(@"<(div|span|p|td)\b[^>]*(?:display\s*:\s*none|mso-hide\s*:\s*all|max-height\s*:\s*0\b)[^>]*>.*?</\1>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HiddenBlock();

    [GeneratedRegex(@"<img\b[^>]*?\balt\s*=\s*""([^""]*)""[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ImageWithAlt();

    [GeneratedRegex(@"<a\b[^>]*?\bhref\s*=\s*""([^""]*)""[^>]*>(.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Anchor();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"<br\s*/?>|</(?:p|div|tr|li|table|h[1-6])>", RegexOptions.IgnoreCase)]
    private static partial Regex LineBreak();

    [GeneratedRegex(@"<[^>]*>")]
    private static partial Regex AnyTag();

    [GeneratedRegex(@"[ \t]*\n[ \t]*")]
    private static partial Regex LineEdges();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex BlankRuns();

    public static string FromHtml(string html)
    {
        var text = NonContent().Replace(html, " ");
        text = HiddenBlock().Replace(text, " ");
        text = ImageWithAlt().Replace(text, match => " " + match.Groups[1].Value + " ");
        text = Anchor().Replace(text, AnchorToText);
        text = Whitespace().Replace(text, " ");
        text = LineBreak().Replace(text, "\n");
        text = AnyTag().Replace(text, " ");
        text = WebUtility.HtmlDecode(text).Replace("\u200C", "").Replace('\u00A0', ' ');
        text = Whitespace().Replace(text, match => match.Value.Contains('\n') ? match.Value : " ");
        text = LineEdges().Replace(text, "\n");
        return BlankRuns().Replace(text, "\n\n").Trim() + "\n";
    }

    private static string AnchorToText(Match match)
    {
        var url = WebUtility.HtmlDecode(match.Groups[1].Value).Trim();
        var label = WebUtility.HtmlDecode(AnyTag().Replace(match.Groups[2].Value, " ")).Replace('\u00A0', ' ');
        label = Whitespace().Replace(label, " ").Trim();
        if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            return label;

        return label.Length == 0 || label == url ? url : $"{label} ({url})";
    }
}
