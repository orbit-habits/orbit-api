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
    internal static bool NamesWholeSet(string message, string title) =>
        ScopeText(message, title) is var text && (WholeSet().IsMatch(text) || WantsNone().IsMatch(text));

    /// <summary>
    /// The records of <paramref name="group"/>, a set of one title in the app list order, that the message settles: the whole set
    /// ("every Water", "my 8 Water habits"), or a counted end of it ("the last 2 Water"). The set is empty when the message
    /// leaves some records out by another word, or when it counts fewer records than the set holds.
    /// </summary>
    internal static IReadOnlyList<Habit> SettledMembers(string message, string title, IReadOnlyList<Habit> group)
    {
        var text = ScopeText(message, title);
        if (LeavesSomeOut().IsMatch(text) || PartialCount().IsMatch(text))
            return [];
        var counts = SeveralMembers().Matches(text).Select(match => CountOf(match.Value)).ToArray();
        if (CountedEnd(text) is { } last)
            return counts is [var only] && only < group.Count ? [.. last ? group.TakeLast(only) : group.Take(only)] : [];
        return counts.All(count => count >= group.Count)
            && (EverySetWord().IsMatch(text) || WantsNone().IsMatch(text) || counts.Length > 0 && OwnedCount().IsMatch(text)) ? group : [];
    }

    /// <summary>True for the last records of a set, false for the first ones, and <c>null</c> when the message counts no end of it.</summary>
    private static bool? CountedEnd(string text)
    {
        var end = OrderedMembers().Match(text) is { Success: true } ordered ? ordered.Value
            : CountAtListEnd().Match(text) is { Success: true } placed ? placed.Value : null;
        return end is null ? null : LastOnes().IsMatch(end);
    }

    private static int CountOf(string word) =>
        int.TryParse(word, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number
        : word switch
        {
            "two" or "dois" or "duas" => 2,
            "three" or "tres" => 3,
            "four" or "quatro" => 4,
            "five" or "cinco" => 5,
            "six" or "seis" => 6,
            "seven" or "sete" => 7,
            "eight" or "oito" => 8,
            "nine" or "nove" => 9,
            _ => 10
        };

    internal static bool NamesMembersByOrder(string message, string title) =>
        OrderedMembers().IsMatch(ScopeText(message, title));

    /// <summary>
    /// The message names a count of more than one record, such as "delete two of them" or "os outros 4", so a
    /// question about which records it means takes several selections.
    /// </summary>
    internal static bool NamesSeveralMembers(string message, string title) => SeveralMembers().IsMatch(ScopeText(message, title));

    /// <summary>The message asks to delete a count of the records, such as "delete two of them and rename the other 4".</summary>
    internal static bool DeletesSeveralMembers(string message, string title) =>
        NamesSeveralMembers(message, title) && DeleteWord().IsMatch(ScopeText(message, title));

    /// <summary>The question asks only which records to delete or only which records to rename, so an answer has one meaning.</summary>
    internal static bool AsksForOneAction(string question, string title) =>
        ScopeText(question, title) is var text && DeleteWord().IsMatch(text) != RenameWord().IsMatch(text);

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
    private const string SetWord = @"(?:all|every|each|both|todo|toda|todos|todas|ambos|ambas|tudo)";
    private const string Quantity = @"(?:\d+|one|two|three|four|five|six|seven|eight|nine|ten|um|uma|dois|duas|tres|quatro|cinco|seis|sete|oito|nove|dez)";
    private const string SomeWord = @"(?:some|few|several|half|couple|alguns|algumas|varios|varias|metade|poucos|poucas)";
    private const string Order = @"(?:first|last|top|bottom|primeir[oa]s?|ultim[oa]s?)";
    private const string Joiner = @"(?:the|of|other|single|and|o|a|os|as|de|do|da|dos|das|no|na|nos|nas|e)";
    internal const string TimeOrFillerNoun = @"(?:minutes?|hours?|days?|daily|weeks?|weekdays?|weekends?|months?|years?|mornings?|afternoons?|evenings?|nights?|times?|mondays?|tuesdays?|wednesdays?|thursdays?|fridays?|saturdays?|sundays?|things?|ways?"
        + @"|minutos?|horas?|dias?|semanas?|fim(?!\s+da\s+lista)|fins|mes|meses|anos?|manhas?|tardes?|noites?|madrugadas?|vez|vezes|segundas?|tercas?|quartas?|quintas?|sextas?|sabados?|domingos?|feiras?|coisas?|formas?|maneiras?|jeitos?)";
    private const string WholePeriod = TimeOrFillerNoun + @"\s+(?:todo|toda|todos|todas)";
    private const string FillerPhrase = @"(?:(?:is|s)\s+all|all\s+(?:right|good|in\s+all)|(?:first\s+of|at|after|above)\s+all|each\s+other"
        + @"|e\s+tudo|tudo\s+(?:bem|bom|certo|ok)|(?:acima|antes|apesar)\s+de\s+tudo)";

    [GeneratedRegex(@"\b(?:(?:" + SetWord + "|" + Quantity + "|" + Order + "|" + Joiner + @")\s+)+" + TimeOrFillerNoun + @"\b|\b" + WholePeriod + @"\b|\b" + FillerPhrase + @"\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex NotAboutTheSet();

    [GeneratedRegex(@"\b(?:[2-9]|[1-9]\d+|two|three|four|five|six|seven|eight|nine|ten|dois|duas|tres|quatro|cinco|seis|sete|oito|nove|dez)\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex SeveralMembers();

    [GeneratedRegex(@"\b(?<!\b(?:not|t|never|nao|nunca|sem)\s)(?:delet\w+|remov\w+|eras\w+|wip(?:e|ed|ing)|apag\w+|exclu\w+|elimin\w+|tir(?:a|ar|e|em))\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex DeleteWord();

    [GeneratedRegex(@"\b(?:renam\w+|renome\w+)\b", RegexOptions.CultureInvariant)]
    private static partial Regex RenameWord();

    [GeneratedRegex(@"\b" + SetWord + @"\b|\b(?:habits|habitos)\s+(?:called|named|titled|chamados|chamadas|intitulados)\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex WholeSet();

    [GeneratedRegex(@"\b" + SetWord + @"\b", RegexOptions.CultureInvariant)]
    private static partial Regex EverySetWord();

    [GeneratedRegex(@"\b(?:not|t|never)\s+(?:want|need|use|do)\s+(?:\w+\s+)?any\b|\bnao\s+(?:quero|preciso|uso|faco)\s+(?:\w+\s+){0,2}nenhuma?\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex WantsNone();

    [GeneratedRegex(@"\b(?:others?|outr[oa]s?|rest|resto|restantes?|remaining|demais|except|but|menos|exceto|fora|one|um|uma"
        + @"|second|third|fourth|fifth|sixth|segund[oa]|terceir[oa]|quart[oa]|quint[oa]|sext[oa])\b", RegexOptions.CultureInvariant)]
    private static partial Regex LeavesSomeOut();

    [GeneratedRegex(@"\b(?:my|the|these|those|meus|minhas|os|as|estes|estas|esses|essas)\s+" + Quantity + @"\s+(?:(?:habits|habitos)\s+)?\|",
        RegexOptions.CultureInvariant)]
    private static partial Regex OwnedCount();

    [GeneratedRegex(@"\b" + Quantity + @"\s+(?:(?:habits|habitos)\s+)?\|\s+(?:(?:habits|habitos)\s+)?(?:at|from|on|do|no|da|na)\s+(?:the\s+)?"
        + @"(?:end|bottom|top|start|beginning|fim|final|topo|comeco|inicio)\b", RegexOptions.CultureInvariant)]
    private static partial Regex CountAtListEnd();

    [GeneratedRegex(@"\b(?:last|bottom|ultim[oa]s?|end|fim|final)\b", RegexOptions.CultureInvariant)]
    private static partial Regex LastOnes();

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
