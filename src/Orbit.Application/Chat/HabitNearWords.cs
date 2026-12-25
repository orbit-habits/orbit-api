using Orbit.Application.Habits.Services;

namespace Orbit.Application.Chat;

/// <summary>
/// Finds a habit title when the search has a typo of one or two letters, for a search that the strict prefix match of
/// <see cref="HabitNameMatcher.Matches"/> does not find. A word with a near meaning is no match: the model that reads the
/// list knows the meaning, and a list that says "found" for another item makes it change the wrong one.
/// </summary>
public static class HabitNearWords
{
    public static bool Matches(string title, string search)
    {
        var searchWords = HabitNameMatcher.Normalize(search).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (searchWords.Length == 0)
            return false;
        var titleWords = HabitNameMatcher.Normalize(title).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return searchWords.All(word => titleWords.Any(candidate => Near(word, candidate)));
    }

    private static bool Near(string searchWord, string titleWord) =>
        titleWord.StartsWith(searchWord, StringComparison.Ordinal)
        || Typo(searchWord, titleWord);

    private static bool Typo(string searchWord, string titleWord)
    {
        if (searchWord.Length < 5)
            return false;
        var allowed = searchWord.Length >= 8 ? 2 : 1;
        return Math.Abs(searchWord.Length - titleWord.Length) <= allowed
            && FuzzyMatcher.LevenshteinDistance(searchWord, titleWord) <= allowed;
    }
}
