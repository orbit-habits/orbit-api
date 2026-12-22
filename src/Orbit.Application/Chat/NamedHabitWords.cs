using System.Text.RegularExpressions;
using Orbit.Domain.Entities;

namespace Orbit.Application.Chat;

/// <summary>Finds whether a message names a habit by a word of its title.</summary>
internal static partial class NamedHabitWords
{
    /// <summary>
    /// True when the message holds a word of a title that opens no other activity. A word names a title word when the two are equal, or when
    /// both have five letters or more and the same first five letters. In "walk the dog" the word opens an activity with its own object, so it
    /// names no habit Walk, and it names the habit Walk the dog. A word that only joins others, such as "de" or "the", names nothing.
    /// </summary>
    internal static bool Name(string message, IEnumerable<string> titles) => NamedIn(HabitNameMatcher.Normalize(message).Split(' '), titles).Count > 0;

    /// <summary>
    /// True when the message holds, for each title, a word that names it and none of the others. "alongar + diario + chá" names Alongar,
    /// Escrever no diário and Tomar chá. "hábitos de leitura" does not tell Leitura de livros from Leitura de notícias.
    /// </summary>
    internal static bool NameEachApart(string message, IReadOnlyList<string> titles)
    {
        var words = HabitNameMatcher.Normalize(message).Split(' ');
        var named = titles.Select(title => NamedIn(words, [title])).ToArray();
        return named.Select((own, index) => own.Except(named.Where((_, other) => other != index).SelectMany(word => word))).All(own => own.Any());
    }

    /// <summary>
    /// The habits that the message names, each by a word of its own title that no habit of another title has, so "apaga agua e caminhada"
    /// names Beber água and Caminhada. A habit that shares its title with another one, and a habit that shares each named word with a habit
    /// of another title, is left out: such a word does not tell which habit the person means.
    /// </summary>
    internal static IReadOnlyList<Habit> NamedEachApart(string message, IReadOnlyCollection<Habit> habits)
    {
        var words = HabitNameMatcher.Normalize(message).Split(' ');
        var groups = habits.GroupBy(habit => HabitNameMatcher.TitleKey(habit.Title)).ToArray();
        var named = groups.Select(group => NamedIn(words, [group.First().Title])).ToArray();
        return [.. groups.Where((group, index) => group.Count() == 1
                && named[index].Except(named.Where((_, other) => other != index).SelectMany(word => word)).Any())
            .Select(group => group.Single())];
    }

    private static HashSet<string> NamedIn(string[] words, IEnumerable<string> titles)
    {
        var named = titles.SelectMany(title => HabitNameMatcher.Normalize(title).Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Where(word => !Joiner().IsMatch(word)).ToHashSet(StringComparer.Ordinal);
        return [.. Enumerable.Range(0, words.Length).Where(index => IsNamed(words[index], named) && !OpensOtherActivity(words, index, named))
            .Select(index => words[index])];
    }

    private static bool IsNamed(string word, IReadOnlySet<string> named) => named.Contains(word)
        || word.Length >= 5 && named.Any(title => title.Length >= 5 && string.CompareOrdinal(word, 0, title, 0, 5) == 0);

    private static bool OpensOtherActivity(string[] words, int index, IReadOnlySet<string> named)
    {
        var after = words.Skip(index + 1).ToArray();
        var article = after.TakeWhile(word => Article().IsMatch(word)).Count();
        return article > 0 && article < after.Length && !IsNamed(after[article], named) && !NoObject().IsMatch(after[article]);
    }

    /// <summary>The words between a verb and its object. "a" and "as" are not here: "caminhada as 19h" gives a time.</summary>
    [GeneratedRegex("^(?:the|my|our|with|o|os|com|meu|meus|minha|minhas)$", RegexOptions.CultureInvariant)]
    private static partial Regex Article();

    [GeneratedRegex("^(?:an?|the|my|our|your|and|or|of|to|in|on|at|by|for|with|from|os?|as|e|ou|uma?|d[aeo]s?|n[ao]s?|em|ao?s?|com|por|para|pr[ao]s?|meus?|minhas?|seus?|suas?)$", RegexOptions.CultureInvariant)]
    private static partial Regex Joiner();

    [GeneratedRegex(@"^(?:\d.*|same|usual|mesm[oa]s?|" + HabitSetRequestScope.TimeOrFillerNoun + ")$", RegexOptions.CultureInvariant)]
    private static partial Regex NoObject();
}
