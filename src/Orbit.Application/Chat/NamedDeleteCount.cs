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

    public static int? Of(IReadOnlyList<string> messages)
    {
        foreach (var message in messages.Reverse())
        {
            var clauses = ClauseBreak().Split(message).Select(HabitNameMatcher.Normalize).ToArray();
            var words = clauses.Sum(clause => DeleteWord().Count(clause));
            if (words == 0)
                continue;
            var counted = clauses.SelectMany(clause => CountedDelete().Matches(clause)).ToArray();
            return counted.Length == words
                ? counted.SelectMany(match => match.Groups["count"].Captures).Sum(capture => Value(capture.Value))
                : null;
        }
        return null;
    }

    /// <summary>
    /// The groups that the count limits: those whose title the counting message names or, when it names no title of
    /// <paramref name="titles"/> or of the groups, those that the newest older message with such a title names. A count
    /// for one title sets no limit on another, even when that title has one habit left.
    /// </summary>
    public static Habit[][] Limited(IReadOnlyList<string> messages, IReadOnlyList<Habit[]> groups, IReadOnlyCollection<string> titles)
    {
        string[] known = [.. titles.Concat(groups.Select(group => group[0].Title)).Distinct(StringComparer.Ordinal)];
        return messages.Reverse()
            .SkipWhile(message => !ClauseBreak().Split(message).Any(clause => DeleteWord().IsMatch(HabitNameMatcher.Normalize(clause))))
            .Where(message => known.Any(title => HabitNameMatcher.MentionsTitle(message, title)))
            .Select(message => groups.Where(group => HabitNameMatcher.MentionsTitle(message, group[0].Title)).ToArray())
            .FirstOrDefault() ?? [];
    }

    private static int Value(string word) =>
        int.TryParse(word, out var digits) ? digits : Array.FindIndex(Numbers, names => names.Split('|').Contains(word)) + 1;

    private const string Verb = @"(?<!\b(?:don t|dont|not|never|nao|nunca) )\b(?:delete|remove|drop|erase|apaga|apagar|apague"
        + @"|exclui|excluir|exclua|deleta|deletar|remover|remova|tira|tirar)\b";

    private const string Count = @"(?<count>[1-9]\d?|one|two|three|four|five|six|seven|eight|nine|ten|um|uma|dois|duas|tres|quatro"
        + @"|cinco|seis|sete|oito|nove|dez)\b(?! \d)";

    private const string Lead = @"(?:(?:only|just|apenas|somente|so) )?(?:(?:the|os|as) )?(?:(?:first|last|primeir[oa]s|ultim[oa]s) )?";

    [GeneratedRegex(Verb, RegexOptions.CultureInvariant)]
    private static partial Regex DeleteWord();

    [GeneratedRegex(Verb + " " + Lead + Count + @"(?:.*? (?:and|e) " + Count + ")*", RegexOptions.CultureInvariant)]
    private static partial Regex CountedDelete();

    [GeneratedRegex(@"[,;!?\n]|\.(?=\s|$)")]
    private static partial Regex ClauseBreak();
}
