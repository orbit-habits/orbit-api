using System.Globalization;
using System.Text;

namespace Orbit.Application.Chat;

public static class HabitNameMatcher
{
    public static string Normalize(string value)
    {
        var result = new StringBuilder();
        foreach (var character in value.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark)
                continue;
            result.Append(char.IsLetterOrDigit(character) ? char.ToLowerInvariant(character) : ' ');
        }
        return string.Join(' ', result.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>
    /// The key that says two habit titles are one title: <see cref="Normalize"/>, so case, accents, punctuation and
    /// spaces do not count. A title with no letter or digit has its <see cref="SymbolText"/>, so different emoji stay
    /// two, and a title of only punctuation has its <see cref="PunctuationText"/>. Only a missing or blank title, which
    /// no habit has, gives the empty key.
    /// </summary>
    public static string TitleKey(string? title) =>
        title is null ? string.Empty
        : Normalize(title) is { Length: > 0 } normalized ? normalized
        : SymbolText(title) is { Length: > 0 } symbols ? symbols
        : PunctuationText(title);

    /// <summary>
    /// The text as tokens one space apart: each word of letters and digits, folded as <see cref="Normalize"/> folds it,
    /// and each other text element (a whole emoji with its skin tone, joiners and keycap) as a token of its own. A
    /// variation selector or an accent does not count. Punctuation and spaces only separate the tokens, but an emoji in
    /// <see cref="PunctuationEmoji"/> is a token.
    /// </summary>
    private static string SymbolText(string value)
    {
        var tokens = new List<string>();
        var word = new StringBuilder();
        var elements = StringInfo.GetTextElementEnumerator(value);
        while (elements.MoveNext())
        {
            var element = new StringBuilder();
            foreach (var character in elements.GetTextElement().Normalize(NormalizationForm.FormD))
                if (CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark)
                    element.Append(char.ToLowerInvariant(character));
            var text = element.ToString();
            if (text.Length > 0 && text.All(char.IsLetterOrDigit))
            {
                word.Append(text);
                continue;
            }
            if (word.Length > 0)
                tokens.Add(word.ToString());
            word.Clear();
            if (!text.All(SeparatesTokens))
                tokens.Add(text);
        }
        if (word.Length > 0)
            tokens.Add(word.ToString());
        return string.Join(' ', tokens);
    }

    /// <summary>
    /// The emoji that the Unicode emoji data puts in a punctuation category: ‼ ⁉ 〰 〽. Each is an emoji token, with or
    /// without a variation selector. "#" and "*" are not here, because they are emoji only in a keycap, which keeps its
    /// enclosing mark.
    /// </summary>
    private const string PunctuationEmoji = "‼⁉〰〽";

    private static bool SeparatesTokens(char character) =>
        char.IsWhiteSpace(character) || char.IsPunctuation(character) && !PunctuationEmoji.Contains(character);

    /// <summary>
    /// The text of a title of only punctuation, where the punctuation is all the title holds and thus counts. A variation
    /// selector or an accent does not count, and each run of spaces is one space. A blank text gives an empty text.
    /// </summary>
    private static string PunctuationText(string value)
    {
        var folded = value.Normalize(NormalizationForm.FormD)
            .Where(character => CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark);
        return string.Join(' ', string.Concat(folded).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    public static bool Matches(string title, string search)
    {
        var normalized = Normalize(search);
        if (normalized.Length == 0)
            return false;
        var titleWords = Normalize(title).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return normalized.Split(' ').All(word => titleWords.Any(candidate => candidate.StartsWith(word, StringComparison.Ordinal)));
    }
}
