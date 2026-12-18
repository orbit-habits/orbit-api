using System.Globalization;
using System.Text.RegularExpressions;
using Orbit.Domain.Entities;

namespace Orbit.Application.Chat;

/// <summary>
/// Reads how a message scopes a set of same-titled records. A message that names the whole set, or members by
/// order, gives a write a clear target, so the write needs no question. A set or order word counts only when it
/// scopes the records: a word in a time phrase (every day, last week, todos os dias), in a filler phrase (one last
/// thing, that is all, tudo bem) or in the shared title (Top 3 Stretch) names no set.
/// </summary>
internal static partial class HabitSetRequestScope
{
    internal static bool NamesWholeSet(string message, string title) => WholeSet().IsMatch(ScopeText(message, title));

    internal static bool NamesMembersByOrder(string message, string title) =>
        OrderedMembers().IsMatch(ScopeText(message, title));

    /// <summary>
    /// The message names a count of more than one record, such as "delete two of them" or "os outros 4", so a
    /// question about which records it means takes several selections.
    /// </summary>
    internal static bool NamesSeveralMembers(string message, string title) => SeveralMembers().IsMatch(ScopeText(message, title));

    /// <summary>
    /// The message points at more than one record: the whole set, members by order, a count, or a plural of the title or of
    /// "habit" next to it.
    /// </summary>
    internal static bool NamesSeveral(string message, string title) => NamesWholeSet(message, title)
        || NamesMembersByOrder(message, title) || NamesSeveralMembers(message, title) || NamesPlural(message, title);

    /// <summary>
    /// The message names every record of its action: a set word, a count of records with the words their names start
    /// with, or a counted list. A count of some records of a set, such as "2 of my habits" or "some of these 3", names none of them.
    /// </summary>
    internal static bool NamesEveryItem(string message)
    {
        var text = ScopeText(message, string.Empty);
        return EverySetWord().IsMatch(text) || (CountedPrefixSet().IsMatch(text) || CountedRanges(text).Any() || ListsCountedNames(message)) && !PartialCount().IsMatch(text);
    }

    /// <summary>
    /// The message counts its records and lists as many names after a colon, such as "create these 3 habits: Read, Run, Sleep".
    /// </summary>
    private static bool ListsCountedNames(string message)
    {
        for (var colon = message.IndexOf(':'); colon >= 0; colon = message.IndexOf(':', colon + 1))
        {
            var counts = CountWord().Matches(HabitNameMatcher.Normalize(message[..colon])).Select(match => match.Value).ToHashSet(StringComparer.Ordinal);
            var names = message[(colon + 1)..].Split(ListSeparators, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (counts.Contains(names.Length.ToString(CultureInfo.InvariantCulture)))
                return true;
        }
        return false;
    }

    /// <summary>
    /// The message counts its records and names them as a numbered range, such as "my 80 habits from Bulk 01 to Bulk 80":
    /// the count is the size of the range.
    /// </summary>
    private static IEnumerable<(string Prefix, int From, int To)> CountedRanges(string text)
    {
        var counts = CountWord().Matches(NumberedRange().Replace(text, Break)).Select(match => match.Value).ToHashSet(StringComparer.Ordinal);
        foreach (Match range in NumberedRange().Matches(text))
        {
            if (int.TryParse(range.Groups["from"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var from)
                && int.TryParse(range.Groups["to"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var to)
                && to > from && counts.Contains((to - from + 1).ToString(CultureInfo.InvariantCulture)))
                yield return (range.Groups["prefix"].Value, from, to);
        }
    }

    /// <summary>
    /// The habits that the message counts and names, by the start of their titles ("my 80 habits that start with Bulk") or
    /// by a numbered range, in the order of the range. The set is empty when the account holds another number of such habits,
    /// or when the message takes members by order or takes only a part of a range.
    /// </summary>
    internal static IReadOnlyList<Habit> CountedSet(string message, IReadOnlyCollection<Habit> habits)
    {
        if (NamesMembersByOrder(message, string.Empty))
            return [];
        var prefixed = PrefixedSet(message, habits);
        return prefixed.Count > 0 ? prefixed : RangeSet(message, habits);
    }

    private static IReadOnlyList<Habit> PrefixedSet(string message, IReadOnlyCollection<Habit> habits)
    {
        var counted = CountedPrefix().Match(HabitNameMatcher.Normalize(message));
        if (!counted.Success || !int.TryParse(counted.Groups["count"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var count))
            return [];
        var words = counted.Groups["prefix"].Value.Split(' ');
        for (var length = 1; length <= words.Length; length++)
        {
            var prefix = string.Join(' ', words.Take(length));
            var set = habits.Where(habit => $"{HabitNameMatcher.Normalize(habit.Title)} ".StartsWith($"{prefix} ", StringComparison.Ordinal)).ToArray();
            if (set.Length == count)
                return set;
            if (set.Length < count)
                return [];
        }
        return [];
    }

    private static Habit[] RangeSet(string message, IReadOnlyCollection<Habit> habits)
    {
        var text = ScopeText(message, string.Empty);
        if (PartialCount().IsMatch(text))
            return [];
        var numbered = habits.Select(habit => (Habit: habit, Title: NumberedTitle().Match(HabitNameMatcher.Normalize(habit.Title))))
            .Select(entry => (entry.Habit, Prefix: entry.Title.Groups["prefix"].Value,
                Number: int.TryParse(entry.Title.Groups["number"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : (int?)null))
            .Where(entry => entry.Number is not null)
            .OrderBy(entry => entry.Number)
            .ToArray();
        return CountedRanges(text)
            .Select(range => (Size: range.To - range.From + 1, Set: numbered
                .Where(entry => entry.Prefix == range.Prefix && entry.Number >= range.From && entry.Number <= range.To)
                .Select(entry => entry.Habit).ToArray()))
            .FirstOrDefault(range => range.Set.Length == range.Size).Set ?? [];
    }

    private static bool NamesPlural(string message, string title)
    {
        var words = Regex.Escape(HabitNameMatcher.Normalize(title));
        return words.Length > 0 && Regex.IsMatch(HabitNameMatcher.Normalize(message),
            $@"\b(?:{words}(?:s| habits| habitos)|(?:habits|habitos) {words})\b",
            RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    }

    /// <summary>
    /// The message without its time phrases, filler phrases and title. Each removed phrase leaves a break, so the
    /// words on its two sides cannot join into a new set or order phrase.
    /// </summary>
    private static string ScopeText(string message, string title)
    {
        var text = NotAboutTheSet().Replace(HabitNameMatcher.Normalize(message), Break);
        var normalizedTitle = HabitNameMatcher.Normalize(title);
        return normalizedTitle.Length == 0 ? text : Regex.Replace(text, @"\b" + Regex.Escape(normalizedTitle) + @"\b", Break,
            RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    }

    private static readonly string[] ListSeparators = [",", ";", "\n", " and ", " e "];

    private const string Break = " | ";
    private const string StartsWith = "(?:start(?:s|ing)? with|comecam com|comecando com)";
    private const string SetWord = @"(?:all|every|each|both|todos|todas|ambos|ambas|tudo)";
    private const string Quantity = @"(?:\d+|one|two|three|four|five|six|seven|eight|nine|ten|um|uma|dois|duas|tres|quatro|cinco|seis|sete|oito|nove|dez)";
    private const string SomeWord = @"(?:some|few|several|half|couple|alguns|algumas|varios|varias|metade|poucos|poucas)";
    private const string Order = @"(?:first|last|top|bottom|primeir[oa]s?|ultim[oa]s?)";
    private const string Joiner = @"(?:the|of|other|single|and|o|a|os|as|de|do|da|dos|das|no|na|nos|nas|e)";
    private const string TimeOrFillerNoun = @"(?:minutes?|hours?|days?|daily|weeks?|weekdays?|weekends?|months?|years?|mornings?|afternoons?|evenings?|nights?|times?|mondays?|tuesdays?|wednesdays?|thursdays?|fridays?|saturdays?|sundays?|things?|ways?"
        + @"|minutos?|horas?|dias?|semanas?|fim|fins|mes|meses|anos?|manhas?|tardes?|noites?|madrugadas?|vez|vezes|segundas?|tercas?|quartas?|quintas?|sextas?|sabados?|domingos?|feiras?|coisas?|formas?|maneiras?|jeitos?)";
    private const string FillerPhrase = @"(?:(?:is|s)\s+all|all\s+(?:right|good|in\s+all)|(?:first\s+of|at|after|above)\s+all|each\s+other"
        + @"|e\s+tudo|tudo\s+(?:bem|bom|certo|ok)|(?:acima|antes|apesar)\s+de\s+tudo)";

    [GeneratedRegex(@"\b(?:(?:" + SetWord + "|" + Quantity + "|" + Order + "|" + Joiner + @")\s+)+" + TimeOrFillerNoun + @"\b|\b" + FillerPhrase + @"\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex NotAboutTheSet();

    [GeneratedRegex(@"\b(?:[2-9]|[1-9]\d+|two|three|four|five|six|seven|eight|nine|ten|dois|duas|tres|quatro|cinco|seis|sete|oito|nove|dez)\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex SeveralMembers();

    [GeneratedRegex(@"\b" + SetWord + @"\b|\b(?:habits|habitos)\s+(?:called|named|titled|chamados|chamadas|intitulados)\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex WholeSet();

    [GeneratedRegex(@"\b" + SetWord + @"\b", RegexOptions.CultureInvariant)]
    private static partial Regex EverySetWord();

    [GeneratedRegex(@"\b(?:[2-9]|[1-9]\d+)\b.*\b" + StartsWith + @"\b", RegexOptions.CultureInvariant)]
    private static partial Regex CountedPrefixSet();

    [GeneratedRegex(@"\b(?<prefix>[a-z]+(?: [a-z]+)*) (?<from>\d+) (?:ate|until|through|to|a) \k<prefix> (?<to>\d+)\b", RegexOptions.CultureInvariant)]
    private static partial Regex NumberedRange();

    [GeneratedRegex(@"\b(?:[2-9]|[1-9]\d+)\b", RegexOptions.CultureInvariant)]
    private static partial Regex CountWord();

    [GeneratedRegex(@"^(?<prefix>.+) (?<number>\d+)$", RegexOptions.CultureInvariant)]
    private static partial Regex NumberedTitle();

    [GeneratedRegex(@"\b(?<!\bcada )" + Quantity + @"\s+(?:of|d[aeo]s?|des[st][ae]s)\b|\b" + SomeWord + @"\b", RegexOptions.CultureInvariant)]
    private static partial Regex PartialCount();

    [GeneratedRegex(@"\b(?<count>[2-9]|[1-9]\d+)\b.*?\b" + StartsWith + @"\s+(?<prefix>.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex CountedPrefix();

    [GeneratedRegex(@"\b" + Quantity + @"\s+(?:\w+\s+)?" + Order + @"\b|\b" + Order + @"\s+(?:\w+\s+)?" + Quantity + @"\b|\b(?:primeiros|primeiras|ultimos|ultimas)\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex OrderedMembers();
}
