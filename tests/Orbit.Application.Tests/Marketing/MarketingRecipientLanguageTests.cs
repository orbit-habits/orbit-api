using FluentAssertions;
using Orbit.Application.Marketing;

namespace Orbit.Application.Tests.Marketing;

public class MarketingRecipientLanguageTests
{
    [Theory]
    [InlineData("en", "America/Sao_Paulo", "en")]
    [InlineData("pt-BR", "Europe/Lisbon", "pt-BR")]
    [InlineData(null, "America/Sao_Paulo", "pt-BR")]
    [InlineData("", "America/Rio_Branco", "pt-BR")]
    [InlineData("  ", " america/fortaleza ", "pt-BR")]
    [InlineData(null, "Europe/Lisbon", "en")]
    [InlineData(null, "America/Argentina/Buenos_Aires", "en")]
    [InlineData(null, "", "en")]
    [InlineData(null, null, "en")]
    public void Resolve_SavedLanguageWins_ThenBrazilianZone_ThenEnglish(string? saved, string? timeZone, string expected)
    {
        MarketingRecipientLanguage.Resolve(saved, timeZone).Should().Be(expected);
    }

    [Theory]
    [InlineData("<!DOCTYPE html><html></html>", true)]
    [InlineData("\uFEFF \n<!doctype HTML>\n<html><body></body></HTML>", true)]
    [InlineData("<html lang=\"en\"><body></body></html>", true)]
    [InlineData("<p>Fragment</p>", false)]
    [InlineData("<!DOCTYPE html><html><body>never closed", false)]
    [InlineData("", false)]
    public void IsCompleteDocument_NeedsAnOpeningAndAClosingHtmlTag(string html, bool expected)
    {
        MarketingBody.IsCompleteDocument(html).Should().Be(expected);
    }
}
