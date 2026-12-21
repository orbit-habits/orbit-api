using System.Text.RegularExpressions;
using Orbit.Domain.Entities;

namespace Orbit.Application.Chat;

/// <summary>
/// A message that deletes some habits of one title and edits "the other 4" of them names every habit that stays. So does a
/// message that edits "the first 4" when those are the ones that stay. When the change list edits only some of them, the code
/// gives the edit the rest of the group, never the model: the preview shows each one before the person approves.
/// </summary>
internal static partial class OtherMembers
{
    private const int RecentMessages = 4;

    public static IReadOnlyList<ProposedChange> Apply(IReadOnlyList<ProposedChange> changes, IReadOnlyList<Habit[]>? groups,
        IReadOnlyList<string>? personMessages)
    {
        if (groups is null || personMessages is null || AnsweredListEnd.Only(changes, "bulk_delete_habits") is not { } removal
            || AnsweredListEnd.Only(changes, "bulk_update_habits") is not { } edit)
            return changes;
        var (removed, edited) = (AnsweredListEnd.Records(removal.Arguments), AnsweredListEnd.Records(edit.Arguments));
        if (removed.Length == 0 || edited.Length == 0 || removed.Intersect(edited).Any())
            return changes;
        var ids = groups.Select(group => group.Select(habit => habit.Id).ToArray())
            .FirstOrDefault(group => removed.Concat(edited).All(group.Contains));
        var others = ids?.Except(removed).ToArray() ?? [];
        if (others.Length <= edited.Distinct().Count()
            || !personMessages.TakeLast(RecentMessages).Any(message => NamesTheOthers(message, others.Length) || EditsTheEnd(message, others, ids!))
            || AnsweredListEnd.With(edit, others, ids!) is not { } completed)
            return changes;
        return [.. changes.Select(change => change == edit ? completed : change)];
    }

    /// <summary>The message names the habits that stay: with their exact number, or with no number at all.</summary>
    internal static bool NamesTheOthers(string message, int count)
    {
        var text = HabitNameMatcher.Normalize(message);
        var counted = CountedOthers().Matches(text);
        return counted.Count > 0
            ? counted.Any(match => AnsweredListEnd.NumberOf(match.Groups["count"].Value) == count)
            : AllOthers().IsMatch(text);
    }

    /// <summary>The message edits a counted end of the group, such as "rename the first 4", and those are the habits that stay.</summary>
    private static bool EditsTheEnd(string message, Guid[] others, Guid[] group) =>
        CountedEnd().Matches(HabitNameMatcher.Normalize(message)).Any(match => !match.Groups["keep"].Success
            && AnsweredListEnd.NumberOf(match.Groups["count"].Value) == others.Length
            && others.SequenceEqual(match.Groups["last"].Success ? group[^others.Length..] : group[..others.Length]));

    [GeneratedRegex(@"\b(?:(?<keep>keep|mantem|manter|mantenha|mantendo|fica com|deixa) )?(?:(?:the|os|as) )?"
        + @"(?:(?:first|primeir[oa]s|(?<last>last|ultim[oa]s)) (?<count>" + AnsweredListEnd.Count + @")"
        + @"|(?<count>" + AnsweredListEnd.Count + @") (?:first|primeir[oa]s|(?<last>last|ultim[oa]s)))\b", RegexOptions.CultureInvariant)]
    internal static partial Regex CountedEnd();

    [GeneratedRegex(@"\b(?:outr[oa]s|demais|restantes|other|remaining) (?<count>" + AnsweredListEnd.Count + @")\b"
        + @"|\b(?<count>" + AnsweredListEnd.Count + @") (?:outr[oa]s|demais|restantes|others|remaining)\b", RegexOptions.CultureInvariant)]
    private static partial Regex CountedOthers();

    [GeneratedRegex(@"\b(?:[oa]s (?:outr[oa]s|demais|restantes)|o resto|the (?:others|rest|remaining ones|other ones))\b", RegexOptions.CultureInvariant)]
    private static partial Regex AllOthers();
}
