using System.Text.RegularExpressions;

namespace Orbit.Application.Chat;

/// <summary>
/// Reads an answer that only names the place of one record in a list of records with one title, such as "the second one in
/// the list" or "a segunda da lista". The place is the number of the <c>(n of N)</c> label that the card gives the record.
/// A message that says more than the place names no place.
/// </summary>
internal static partial class RecordPlaceAnswer
{
    /// <summary>The place that stands for the last record of the list.</summary>
    internal const int Last = -1;

    /// <summary>The place that the message names, counted from 1 (<see cref="Last"/> for the last record), or <c>null</c> when it names none.</summary>
    internal static int? Of(string message)
    {
        var match = Place().Match(HabitNameMatcher.Normalize(message));
        if (!match.Success)
            return null;
        var word = match.Groups["place"].Value;
        for (var index = 0; index < Words.Length; index++)
            if (Words[index].IsMatch(word))
                return index == Words.Length - 1 ? Last : index + 1;
        return null;
    }

    private static readonly Regex[] Words =
    [
        PlaceWord(@"first|1st|primeir[oa]|1[ºª]"),
        PlaceWord(@"second|2nd|segund[oa]|2[ºª]"),
        PlaceWord(@"third|3rd|terceir[oa]|3[ºª]"),
        PlaceWord(@"fourth|4th|quart[oa]|4[ºª]"),
        PlaceWord(@"fifth|5th|quint[oa]|5[ºª]"),
        PlaceWord(@"sixth|6th|sext[oa]|6[ºª]"),
        PlaceWord(@"last|ultim[oa]")
    ];

    private static Regex PlaceWord(string pattern) =>
        new($"^(?:{pattern})$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    [GeneratedRegex(
        @"^(?:(?:the|a|o)\s+)?(?<place>first|1st|primeir[oa]|1[ºª]|second|2nd|segund[oa]|2[ºª]|third|3rd|terceir[oa]|3[ºª]|fourth|4th|quart[oa]|4[ºª]|fifth|5th|quint[oa]|5[ºª]|sixth|6th|sext[oa]|6[ºª]|last|ultim[oa])"
        + @"(?:\s+(?:one|option|record|habit|item|um|uma|opcao|habito))?(?:\s+(?:in|on|from|of|da|na|do)\s+(?:the\s+)?(?:list|lista))?$",
        RegexOptions.CultureInvariant)]
    private static partial Regex Place();
}
