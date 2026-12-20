namespace Orbit.Application.Chat;

/// <summary>
/// The changes of an incomplete list that the server keeps for the next list of the turn. A list is incomplete when each
/// change of it prepared a preview and the list was returned only because an action is missing or its split needs a check.
/// The model often answers with the missing action alone, so the next list takes each kept change that it leaves out.
/// </summary>
internal static class KeptChanges
{
    /// <summary>
    /// The changes of <paramref name="kept"/> that <paramref name="next"/> leaves out: no change of the next list is of the
    /// same action, and none names a record of the kept change. A next list that sends the action again, or that gives the
    /// record another change, is a correction, so the kept change does not join it.
    /// </summary>
    public static IReadOnlyList<ProposedChange> LeftOutOf(IReadOnlyList<ProposedChange> next, IReadOnlyList<ProposedChange> kept)
    {
        if (next.Count == 0 || kept.Count == 0) return [];
        var records = next.SelectMany(change => ChangeListCompiler.RecordIds(change.Arguments)).ToHashSet();
        return [.. kept.Where(change => !next.Any(other => ChangeDeclarations.SharesAction(change.Kind, other.Kind))
            && !ChangeListCompiler.RecordIds(change.Arguments).Any(records.Contains))];
    }

    /// <summary>
    /// The changes that the server keeps after <paramref name="list"/> returned <paramref name="errors"/>: the whole list when it
    /// is only incomplete, and the changes of <paramref name="kept"/> when the list has another error to correct. Nothing
    /// stays after a list that is held, or after one that names a record in two changes or whose deletes do not fit the number that the person named.
    /// </summary>
    public static IReadOnlyList<ProposedChange> After(IReadOnlyList<ProposedChange> list, IReadOnlyList<ChangeResult> results,
        IReadOnlyList<ChangeError> errors, IReadOnlyList<ProposedChange> kept)
    {
        if (list.Count == 0) return kept;
        if (errors.Count == 0 || errors.Any(error => error.Code == ChangeListCompiler.RecordInTwoChanges || ChangeListCompiler.IsDeleteCountError(error.Code))) return [];
        if (!errors.All(IsIncomplete)) return kept;
        return AllPrepared(list, results) ? list : [];
    }

    /// <summary>True when each change of the list prepared its own preview, so the server can prepare it again.</summary>
    public static bool AllPrepared(IReadOnlyList<ProposedChange> list, IReadOnlyList<ChangeResult> results) =>
        results.Count == list.Count && results.All(result => result.Preview is not null);

    private static bool IsIncomplete(ChangeError error) =>
        error.Code is ChangeListCompiler.ActionMissing or ChangeListCompiler.CheckSplit;
}
