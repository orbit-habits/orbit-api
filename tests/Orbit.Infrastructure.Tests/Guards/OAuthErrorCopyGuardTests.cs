using System.Text.RegularExpressions;
using FluentAssertions;

namespace Orbit.Infrastructure.Tests.Guards;

/// <summary>
/// Bans inline locale copy in <c>OAuthController*.cs</c> and string literals inside <c>RedirectToSignInPage(</c>
/// calls across the OAuth surface, so every authorize error goes through <c>GoogleSignInError</c> and <c>OAuthPageStrings</c>.
/// </summary>
public sealed class OAuthErrorCopyGuardTests
{
    private const string BaseAuthorizeSwitchFixture = """
        var errorMessage = request.GoogleError switch
        {
            "cancelled" => language == "pt-BR"
                ? "O acesso com o Google foi cancelado. Tente novamente ou use seu e-mail."
                : "Google sign-in was cancelled. Try again or use email.",
            "failed" => language == "pt-BR"
                ? "Não foi possível entrar com o Google. Tente novamente ou use seu e-mail."
                : "Google sign-in failed. Try again or use email.",
            "unavailable" => language == "pt-BR"
                ? "O acesso com o Google está indisponível. Use seu e-mail."
                : "Google sign-in is unavailable. Use email instead.",
            DisposableEmailError => OAuthPageStrings.For(language).DisposableEmail,
            _ => null
        };
        """;

    private static readonly Regex CommentsOrChars = new(
        @"//[^\n]*|/\*[\s\S]*?\*/|'(?:\\.|[^'\\\n])*'", RegexOptions.None, TimeSpan.FromSeconds(1));
    private static readonly Regex InlineLocaleTernary = new(
        @"(?:\blanguage\s*(?:==|!=|is)\s*""(?:pt-BR|en)""|""(?:pt-BR|en)""\s*(?:==|!=)\s*\blanguage)\s*\?",
        RegexOptions.None, TimeSpan.FromSeconds(1));
    private static readonly Regex RedirectCall = new(
        @"(?<!RedirectResult\s+)\bRedirectToSignInPage\s*\(", RegexOptions.None, TimeSpan.FromSeconds(1));

    [Fact]
    public void OAuthSource_HoldsNoInlineLocaleTernaryOrStringLiteralSignInErrorRedirect()
    {
        var root = Root();
        var controllers = Directory.GetFiles(Path.Combine(root, "src", "Orbit.Api", "Controllers"), "OAuthController*.cs");
        var oauthFiles = Directory.GetFiles(Path.Combine(root, "src", "Orbit.Api", "OAuth"), "*.cs");
        controllers.Should().NotBeEmpty();
        oauthFiles.Should().NotBeEmpty();

        var violations = controllers.Concat(oauthFiles)
            .OrderBy(path => path, StringComparer.Ordinal)
            .SelectMany(path => Scan(Path.GetRelativePath(root, path).Replace('\\', '/'), File.ReadAllText(path)))
            .ToList();

        violations.Should().BeEmpty(string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void Scan_ReportsThreeHitsOnBaseAuthorizeSwitchFixture()
    {
        Scan("src/Orbit.Api/Controllers/OAuthController.cs", BaseAuthorizeSwitchFixture).Should().HaveCount(3);
    }

    [Fact]
    public void Scan_ReportsStringLiteralInRedirectToSignInPageCall()
    {
        const string fixture = "RedirectToSignInPage(pending, \"failed\");\nRedirectToSignInPage(pending, GoogleSignInError.Failed);";
        Scan("src/Orbit.Api/OAuth/Probe.cs", fixture)
            .Should().Equal("src/Orbit.Api/OAuth/Probe.cs:1: string literal in RedirectToSignInPage argument list");
    }

    private static List<string> Scan(string relativePath, string source)
    {
        var stripped = CommentsOrChars.Replace(source, match => new string(match.Value.Select(ch => ch == '\n' ? '\n' : ' ').ToArray()));
        var violations = new List<string>();
        if (relativePath.StartsWith("src/Orbit.Api/Controllers/OAuthController", StringComparison.Ordinal))
        {
            foreach (Match match in InlineLocaleTernary.Matches(stripped))
                violations.Add($"{relativePath}:{LineNumber(stripped, match.Index)}: inline locale ternary");
        }

        foreach (Match match in RedirectCall.Matches(stripped))
        {
            var literal = FirstQuoteInBalancedCall(stripped, match.Index + match.Length - 1);
            if (literal is { } index)
                violations.Add($"{relativePath}:{LineNumber(stripped, index)}: string literal in RedirectToSignInPage argument list");
        }

        return violations;
    }

    private static int? FirstQuoteInBalancedCall(string source, int openParen)
    {
        for (int i = openParen + 1, depth = 1; i < source.Length && depth > 0; i++)
        {
            if (source[i] == '"') return i;
            if (source[i] == '(') depth++;
            else if (source[i] == ')') depth--;
        }

        return null;
    }

    private static int LineNumber(string source, int index) => source.AsSpan(0, index).Count('\n') + 1;

    private static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Orbit.slnx")))
            directory = directory.Parent;
        return directory!.FullName;
    }
}
