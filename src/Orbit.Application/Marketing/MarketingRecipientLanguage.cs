namespace Orbit.Application.Marketing;

/// <summary>
/// Picks the language of a broadcast recipient. A saved language always wins. A user with no saved
/// language and a Brazilian time zone gets Portuguese. Everyone else gets English.
/// </summary>
public static class MarketingRecipientLanguage
{
    public const string English = "en";
    public const string Portuguese = "pt-BR";

    private static readonly HashSet<string> BrazilianTimeZones = new(StringComparer.OrdinalIgnoreCase)
    {
        "America/Noronha", "America/Belem", "America/Fortaleza", "America/Recife", "America/Araguaina",
        "America/Maceio", "America/Bahia", "America/Sao_Paulo", "America/Campo_Grande", "America/Cuiaba",
        "America/Santarem", "America/Porto_Velho", "America/Boa_Vista", "America/Manaus",
        "America/Eirunepe", "America/Rio_Branco",
    };

    public static string Resolve(string? savedLanguage, string? timeZone)
    {
        if (!string.IsNullOrWhiteSpace(savedLanguage))
            return savedLanguage.Trim();

        return timeZone is not null && BrazilianTimeZones.Contains(timeZone.Trim()) ? Portuguese : English;
    }
}
