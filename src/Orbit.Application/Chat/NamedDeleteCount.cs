using System.Text.RegularExpressions;
using Orbit.Domain.Entities;

namespace Orbit.Application.Chat;

/// <summary>
/// How many records the person names to delete, such as 2 in "delete two of them" or "apaga os 2 últimos". The newest
/// message with a delete word decides, and only a number right after that word counts. A delete word with no such
/// number, or with a negation before it, gives no count, so the server limits nothing.
/// </summary>
internal static partial class NamedDeleteCount
{
    private static readonly string[] Numbers =
        ["one|um|uma", "two|dois|duas", "three|tres", "four|quatro", "five|cinco", "six|seis", "seven|sete", "eight|oito", "nine|nove", "ten|dez"];

    public static int? Of(IReadOnlyList<string> messages) => Counted(messages)?.Total;

    /// <summary>
    /// The delete limit of each title: each count limits the known title that it is about, which only words such as
    /// "of my" separate from it, or each title that starts at that place, and two counts for one title add up
    /// (https://rasa.com/docs/reference/primitives/intents-and-entities). A title further on, such as the new name in
    /// "delete two and rename the others to Water", is not the title of the count. When no count of the message has a
    /// title, each title that the counting message names, or that the newest older message with a known title names, gets
    /// the total of <see cref="Of"/>. When a count has a title, a title with no count of its own has no limit.
    /// </summary>
    public static IReadOnlyDictionary<string, int> Limited(IReadOnlyList<string> messages, IReadOnlyList<Habit[]> groups,
        IReadOnlyCollection<string> titles)
    {
        var limits = new Dictionary<string, int>(StringComparer.Ordinal);
        if (Counted(messages) is not var (from, text, captures, total))
            return limits;
        string[] known = [.. titles.Concat(groups.Select(group => group[0].Title)).Distinct(StringComparer.Ordinal)];
        (string Title, Regex AfterCount)[] patterns = [.. known.Select(title => (title,
            new Regex(@"\G" + TitleLead + Regex.Escape(HabitNameMatcher.Normalize(title)) + @"(?!\w)",
                RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))))];
        foreach (var capture in captures)
        {
            var count = Value(capture.Value);
            foreach (var (title, _) in patterns.Where(entry => entry.AfterCount.IsMatch(text, capture.Index + capture.Length)))
                limits[title] = limits.GetValueOrDefault(title) + count;
        }
        if (limits.Count > 0)
            return limits;
        var named = messages.Take(from + 1).Reverse()
            .Select(message => known.Where(title => HabitNameMatcher.MentionsTitle(message, title)).ToArray())
            .FirstOrDefault(found => found.Length > 0) ?? [];
        return named.ToDictionary(title => title, _ => total, StringComparer.Ordinal);
    }

    private static (int Index, string Text, Capture[] Captures, int Total)? Counted(IReadOnlyList<string> messages)
    {
        for (var index = messages.Count - 1; index >= 0; index--)
        {
            var text = string.Join('\n', ClauseBreak().Split(messages[index]).Select(HabitNameMatcher.Normalize));
            var words = DeleteWord().Count(text);
            if (words == 0)
                continue;
            var matches = CountedDelete().Matches(text);
            if (matches.Count != words)
                return null;
            Capture[] captures = [.. matches.SelectMany(match => match.Groups["count"].Captures)];
            return (index, text, captures, captures.Sum(capture => Value(capture.Value)));
        }
        return null;
    }

    private static int Value(string word) =>
        int.TryParse(word, out var digits) ? digits : Array.FindIndex(Numbers, names => names.Split('|').Contains(word)) + 1;

    private const string Verb = @"(?<!\b(?:don t|dont|not|never|nao|nunca) )\b(?:delete|remove|drop|erase|apaga|apagar|apague"
        + @"|exclui|excluir|exclua|deleta|deletar|remover|remova|tira|tirar|get rid of)\b";

    private const string Count = @"(?<count>[1-9]\d?|one|two|three|four|five|six|seven|eight|nine|ten|um|uma|dois|duas|tres|quatro"
        + @"|cinco|seis|sete|oito|nove|dez)\b(?! \d)";

    private const string TitleLead = @"(?: (?:of|the|my|these|those|extra|old|duplicate|habits?|called|named"
        + @"|de|do|da|dos|das|os|as|meus|minhas|esses|essas|habitos?|chamados?))*? ";

    private const string Lead = @"(?:(?:only|just|apenas|somente|so) )?(?:(?:the|os|as) )?(?:(?:first|last|primeir[oa]s|ultim[oa]s) )?";

    [GeneratedRegex(Verb, RegexOptions.CultureInvariant)]
    private static partial Regex DeleteWord();

    [GeneratedRegex(Verb + " " + Lead + Count + @"(?:.*? (?:and|e) " + Count + ")*", RegexOptions.CultureInvariant)]
    private static partial Regex CountedDelete();

    [GeneratedRegex(@"[,;!?\n]|\.(?=\s|$)")]
    private static partial Regex ClauseBreak();
}
