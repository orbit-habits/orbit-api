namespace Orbit.Application.Chat;

public sealed partial class ChangeListCompiler
{
    /// <summary>True for the code of a list whose deletes do not fit the number of a title that the person asked to delete.</summary>
    public static bool IsDeleteCountError(string? code) => code is DeletesBeyondRequest or DeleteCountMissing or CountWordsNotFound;

    /// <summary>
    /// Checks the selection of the deletes against the number that the model states for each title in
    /// <c>delete_counts</c>, with the earlier previews of the turn. The server reads no number from the words: the stated
    /// words are in a message of the person, a list deletes no more habits of a title than its stated number, and a list
    /// that deletes any habit of a title that two or more habits share, with no kept places, states that number, also when
    /// it deletes all of them. Each error names the argument
    /// to correct, so the model fixes the call or asks the person:
    /// https://docs.anthropic.com/en/docs/agents-and-tools/tool-use/implement-tool-use
    /// </summary>
    private static ChangeError[] DeleteCountErrors(IReadOnlyList<ProposedChange> changes, HeldRecord[] listed,
        IReadOnlyList<HeldPreview> earlier, IReadOnlyList<string> personMessages, IReadOnlyCollection<string> habitTitles)
    {
        var deletesById = changes.Where(IsDelete).ToDictionary(change => change.Id, StringComparer.Ordinal);
        var stated = deletesById.Values.SelectMany(change => (change.DeleteCounts ?? []).Select(count => (change.Id, Count: count))).ToArray();
        var spoken = personMessages.Select(HabitNameMatcher.Normalize).ToArray();
        ChangeError[] unquoted = [.. stated.Where(entry => !Quoted(entry.Count.Words, spoken)).Select(entry => new ChangeError(entry.Id,
            ChangeDeclarations.DeleteCountsArgument, CountWordsNotFound,
            $"No preview is held. The words \"{entry.Count.Words}\" that give the number of \"{entry.Count.Title}\" habits to delete are in no message of the person. "
            + "Copy the exact words of the person that give the number, or ask the person how many to delete."))];
        if (unquoted.Length > 0)
            return unquoted;
        var limits = stated.GroupBy(entry => HabitNameMatcher.Normalize(entry.Count.Title), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Min(entry => entry.Count.Count), StringComparer.Ordinal);
        var totals = habitTitles.GroupBy(HabitNameMatcher.Normalize, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        var deletes = earlier.SelectMany(preview => Records(EarlierSource, preview.Kind, preview.Preview)).Concat(listed)
            .Where(record => record.Deletes && ChangeKinds.KindOf(record.Kind) == "bulk_delete_habits");
        return [.. deletes.GroupBy(record => HabitNameMatcher.Normalize(record.Item.EntityName ?? string.Empty), StringComparer.Ordinal)
            .Select(titled => TitleError([.. titled], limits.TryGetValue(titled.Key, out var limit) ? limit : null,
                totals.GetValueOrDefault(titled.Key), deletesById))
            .OfType<ChangeError>()];
    }

    private static bool Quoted(string words, string[] spoken)
    {
        var normalized = HabitNameMatcher.Normalize(words);
        return normalized.Length > 0 && spoken.Any(message => $" {message} ".Contains($" {normalized} ", StringComparison.Ordinal));
    }

    private static ChangeError? TitleError(HeldRecord[] titled, int? limit, int total,
        IReadOnlyDictionary<string, ProposedChange> deletes)
    {
        var source = titled.FirstOrDefault(record => record.Source != EarlierSource);
        if (source is null)
            return null;
        var title = titled[0].Item.EntityName;
        var count = titled.Select(record => record.Item.EntityId).Distinct().Count();
        if (limit is { } named)
            return count > named
                ? new(source.Source, "habit_ids", DeletesBeyondRequest,
                    $"No preview is held. The number of records that the person named to delete is {named}, and this request deletes {count} of the habits titled \"{title}\". "
                    + "Send the whole list again, and delete only the records that the person named.")
                : null;
        var kept = deletes.TryGetValue(source.Source, out var change) && change.KeptPlaces is { Count: > 0 };
        return Math.Max(count, total) > 1 && !kept
            ? new(source.Source, ChangeDeclarations.DeleteCountsArgument, DeleteCountMissing,
                $"No preview is held. This request deletes {count} of the {total} habits titled \"{title}\", and {ChangeDeclarations.DeleteCountsArgument} states no number for that title. "
                + "Send the whole list again with the number that the person asked to delete and the person's words that give it, or ask the person how many to delete.")
            : null;
    }
}
