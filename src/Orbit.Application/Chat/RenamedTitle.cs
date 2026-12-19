using System.Text;
using System.Text.RegularExpressions;

namespace Orbit.Application.Chat;

/// <summary>
/// Finds, with no model call, a new name for the habits of one title in a message: the words of the title with another
/// quantity, such as "Water - 1.18L" for "Water - 710ml", that no stored habit has. A quantity is a number with a unit,
/// or a bare number that more words of the title follow. A title with no quantity or no word has no such name. A quantity
/// with a unit takes only a quantity with a unit, and a bare number is no new first word, because a count stands there.
/// A name that the person wrote before the title itself is the old name of an applied rename, so it is no new name.
/// </summary>
internal static partial class RenamedTitle
{
    private static readonly HashSet<string> NotUnits = new(StringComparer.Ordinal)
    {
        "st", "nd", "rd", "th", "o", "a", "os", "as", "º", "ª", "x"
    };

    public static bool IsNamed(string title, IEnumerable<string> messages, IEnumerable<string> storedTitles)
    {
        var words = Tokens(title);
        var quantities = words.Select((word, index) => IsQuantity(word, index == words.Length - 1)).ToArray();
        if (!quantities.Contains(true) || words.All(word => char.IsDigit(word[0]))) return false;
        var stored = storedTitles.Select(other => string.Join(' ', Tokens(other))).ToHashSet(StringComparer.Ordinal);
        var windows = messages.Select(Tokens).SelectMany(message => Enumerable.Range(0, Math.Max(0, message.Length - words.Length + 1))
            .Select(start => message[start..(start + words.Length)])).ToArray();
        return windows.Skip(Array.FindLastIndex(windows, window => window.SequenceEqual(words)) + 1)
            .Any(window => (window[0] == words[0] || !IsBare(window[0]))
                && window.Select((word, index) => quantities[index]
                    ? IsQuantity(word, index == words.Length - 1) && (IsBare(words[index]) || !IsBare(word))
                    : word == words[index]).All(fits => fits)
                && !stored.Contains(string.Join(' ', window)));
    }

    private static bool IsQuantity(string token, bool isLast)
    {
        if (!char.IsDigit(token[0])) return false;
        var unit = string.Concat(token.SkipWhile(character => char.IsDigit(character) || character == '.'));
        return unit.Length == 0 ? !isLast : !NotUnits.Contains(unit);
    }

    private static bool IsBare(string token) => token.All(character => char.IsDigit(character) || character == '.');

    private static string[] Tokens(string value) =>
        [.. TokenPattern().Matches(AccentPattern().Replace(value.Normalize(NormalizationForm.FormD), string.Empty).ToLowerInvariant())
            .Select(match => match.Value.Replace(',', '.'))];

    [GeneratedRegex(@"\p{Mn}")]
    private static partial Regex AccentPattern();

    [GeneratedRegex(@"\d+(?:[.,]\d+)*\p{L}*|\p{L}+")]
    private static partial Regex TokenPattern();
}
