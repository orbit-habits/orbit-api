using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat;

/// <summary>
/// One change of the typed change list: its id, its kind and the arguments of that kind. <see cref="Actions"/> holds the
/// actions that the model declares for the response, <see cref="Places"/> the same-title places that it declares for
/// this change, <see cref="KeptPlaces"/> the same-title places that stay when the change is a delete, and
/// <see cref="DeleteCounts"/> the delete number that the model states for each title of a delete.
/// </summary>
public sealed record ProposedChange(string Id, string Kind, JsonElement Arguments,
    IReadOnlyList<string>? Actions = null, IReadOnlyList<int>? Places = null, IReadOnlyList<int>? KeptPlaces = null,
    IReadOnlyList<StatedDeleteCount>? DeleteCounts = null);

/// <summary>
/// The number of habits titled <see cref="Title"/> that the person asks to delete, as the model states it, with the
/// <see cref="Words"/> of the person that give it.
/// </summary>
public sealed record StatedDeleteCount(string Title, int Count, string Words);

/// <summary>One habit that a refusal gives to the model, so the next call needs no lookup.</summary>
public sealed record NamedHabit(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("title")] string Title)
{
    internal static NamedHabit Of(Habit habit) => new(habit.Id.ToString(), habit.Title);
}

/// <summary>
/// One typed error of a change list. <see cref="Change"/> is the id of the change, <see cref="Path"/> the argument that
/// the error names, or an empty text when the error names the whole change.
/// </summary>
public sealed record ChangeError(
    [property: JsonPropertyName("change")] string Change,
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("allowed"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Allowed = null,
    [property: JsonPropertyName("candidates"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Candidates = null,
    [property: JsonPropertyName("records"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<NamedHabit>? Records = null,
    [property: JsonIgnore] IReadOnlyList<string>? Actions = null);

/// <summary>
/// The result of one change after its write tool ran: the preview that it prepared, or its error. A change that the turn
/// merged into another change of the same response prepares no preview of its own and has no error.
/// </summary>
public sealed record ChangeResult(string ChangeId, PendingAgentOperation? Preview, ChangeError? Error);

/// <summary>
/// A preview that an earlier change list of the same turn holds, with the change kind of the write that prepared it.
/// </summary>
public sealed record HeldPreview(string Kind, PendingAgentOperation Preview);

/// <summary>
/// The changes of a list that can run, the changes that wait for the answer of an <c>ask</c> in the same response, and
/// the errors that the list holds before any write runs.
/// </summary>
public sealed record ChangeListCheck(IReadOnlyList<AiToolCall> Runnable, IReadOnlyList<ChangeError> Waiting,
    IReadOnlyList<ChangeError> Errors);

/// <summary>
/// A compiled change list: the result of each change that ran, the errors of the list, and the changes that wait for an
/// answer. A list with an error holds no preview.
/// </summary>
public sealed record ChangeListOutcome(IReadOnlyList<ChangeResult> Results, IReadOnlyList<ChangeError> Errors,
    IReadOnlyList<ChangeError> Waiting)
{
    public bool IsSuccess => Errors.Count == 0;

    /// <summary>The changes of an earlier incomplete list of the turn that joined this list (<see cref="KeptChanges"/>).</summary>
    public IReadOnlyList<ProposedChange> Joined { get; init; } = [];

    /// <summary>The changes that the next list of the turn takes when it leaves them out (<see cref="KeptChanges"/>).</summary>
    public IReadOnlyList<ProposedChange> Kept { get; init; } = [];

    /// <summary>
    /// The actions that a refused list of the turn named and that no list of the turn held yet. A later list of the turn holds
    /// a change of each of them, or it is refused as well. A list with no error clears them.
    /// </summary>
    public IReadOnlyList<string> Owed { get; init; } = [];

    /// <summary>The previews that the list holds: none when the list has an error.</summary>
    public IReadOnlyList<PendingAgentOperation> Previews => IsSuccess ? Prepared(Results) : [];

    internal static IReadOnlyList<PendingAgentOperation> Prepared(IEnumerable<ChangeResult> results) =>
        [.. results.Where(result => result.Preview is not null).Select(result => result.Preview!)];
}

/// <summary>
/// Compiles the typed change list of one model response as one unit, through the write tools and the executor that exist.
/// All atomic changes form one change-set preview, each other change gets its own preview, and one response holds
/// <see cref="MaxPreviews"/> previews at most. A record that a change deletes takes no other change, and two edits do not set one field of a record.
/// A list that declares an action, or that follows a refused list which named an action, and holds no change of it is not complete, and a change holds the same-title places
/// that it declares, and a delete of habits that share a title states how many the person named and deletes no more. If one change fails, the list holds nothing and returns every error in one typed list.
/// </summary>
public sealed partial class ChangeListCompiler(AiToolRegistry registry)
{
    public const int MaxPreviews = 3;
    public const string NotPrepared = "changes_not_prepared";
    public const string UnknownKind = "unknown_kind";
    public const string DuplicateChange = "duplicate_change";
    public const string WaitsForAnswer = "waits_for_answer";
    public const string TooManyPreviews = "too_many_previews";
    public const string MissingField = "missing_field";
    public const string InvalidArguments = "invalid_arguments";
    public const string AskNeeded = "ask_needed";
    public const string RecordNotNamed = "record_not_named";
    public const string CountAsked = "count_asked";
    public const string TitleExists = "title_exists";
    public const string DailyWordIsSchedule = "daily_word_is_schedule";
    public const string AnsweredRecord = "answered_record";
    public const string RecordInTwoChanges = "record_in_two_changes";
    public const string ActionMissing = "action_missing";
    public const string RecordsNotAtPlaces = "records_not_at_places";
    public const string CheckSplit = "check_split";
    public const string RecordsMissing = "records_missing";
    public const string NoRecordSelected = "no_record_selected";
    public const string DeletesBeyondRequest = "deletes_beyond_request";
    public const string DeleteCountMissing = "delete_count_missing";
    public const string CountWordsNotFound = "count_words_not_found";
    public const string RecordNotFound = "record_not_found";
    public const string RecordAmbiguous = "record_ambiguous";

    /// <summary>
    /// The arguments that select the records of each delete and edit kind. A kind that is not here selects every record
    /// when it names none, or it creates, logs or skips.
    /// </summary>
    private static readonly Dictionary<string, string[]> Selectors = new(StringComparer.Ordinal)
    {
        ["bulk_delete_habits"] = ["habit_ids", "filter"],
        ["bulk_update_habits"] = ["filter", BulkItemsArgument.Name, BulkItemsArgument.StoredName],
        ["bulk_reschedule_habits"] = ["filter", BulkItemsArgument.Name, BulkItemsArgument.StoredName],
        ["update_habit"] = ["habit_id"],
        ["update_goal"] = ["goal_id", "items"],
        ["update_goal_status"] = ["goal_id", "items"],
        ["delete_goal"] = ["goal_id", "items"]
    };

    private static readonly HashSet<string> EditKinds = new(StringComparer.Ordinal)
    {
        "update_habit", "bulk_update_habits", "bulk_update_habit_emojis", "update_goal"
    };

    private sealed record HeldRecord(string Source, string Kind, PendingOperationItem Item)
    {
        public bool Deletes => Item.Fields.Any(change => change.Field == "delete");

        public bool Edits => EditKinds.Contains(ChangeKinds.KindOf(Kind));

        public IEnumerable<string> EditedFields => Item.Fields.Select(change => change.Field)
            .Where(name => name is not ("habit_id" or "goal_id"));
    }

    /// <summary>
    /// Checks the list before any write runs. A change of an unknown kind and a change id that repeats are errors. A
    /// change whose arguments name a record of <paramref name="askRecords"/> waits for the answer: it does not run, and it
    /// is not an error of the list. A change in <paramref name="refused"/> is an error of the list and does not run.
    /// </summary>
    public ChangeListCheck Check(IReadOnlyList<ProposedChange> changes, IReadOnlySet<Guid> askRecords,
        IReadOnlyList<ChangeError>? refused = null)
    {
        var kinds = ChangeKinds.All(registry).Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);
        var runnable = new List<AiToolCall>();
        var waiting = new List<ChangeError>();
        var errors = new List<ChangeError>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var change in changes)
        {
            if (string.IsNullOrWhiteSpace(change.Id) || !ids.Add(change.Id))
                errors.Add(new(change.Id, "id", DuplicateChange, "Each change needs its own id."));
            else if (!kinds.Contains(change.Kind))
                errors.Add(new(change.Id, "kind", UnknownKind, $"{change.Kind} is not a change kind.", [.. kinds.Order(StringComparer.Ordinal)]));
            else if (change.Arguments.ValueKind != JsonValueKind.Object)
                errors.Add(new(change.Id, "arguments", InvalidArguments, "The arguments of a change are an object."));
            else if (refused?.FirstOrDefault(error => error.Change == change.Id) is { } refusal)
                errors.Add(refusal);
            else if (SelectionError(change) is { } unselected)
                errors.Add(unselected);
            else if (RecordIds(change.Arguments).Where(askRecords.Contains).ToArray() is { Length: > 0 } held)
                waiting.Add(new(change.Id, "arguments", WaitsForAnswer, "This change names a record of the question in the same response.",
                    Candidates: [.. held.Select(id => id.ToString())]));
            else
                runnable.Add(new AiToolCall(change.Kind, change.Id, change.Arguments));
        }
        return new(runnable, waiting, errors);
    }

    /// <summary>
    /// The refusal of a delete or an edit that names no record: it has no id and no filter. The model corrects a typed error
    /// that names the argument: https://docs.anthropic.com/en/docs/agents-and-tools/tool-use/implement-tool-use
    /// </summary>
    internal static ChangeError? SelectionError(ProposedChange change)
    {
        var kind = ChangeKinds.KindOf(change.Kind);
        if (!Selectors.TryGetValue(kind, out var names)
            || names.Any(name => change.Arguments.TryGetProperty(name, out var value) && !IsBlank(value)))
            return null;
        return new(change.Id, names[0], NoRecordSelected,
            $"This {change.Kind} call selects no record, so it changes nothing. Send it again with {string.Join(" or ", names.Take(2))}.");
    }

    private static bool IsBlank(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null => true,
        JsonValueKind.String => string.IsNullOrWhiteSpace(value.GetString()),
        JsonValueKind.Array => value.GetArrayLength() == 0,
        JsonValueKind.Object => value.EnumerateObject().All(property => IsBlank(property.Value)),
        _ => false
    };

    /// <summary>
    /// Decides the list after its writes ran: the error of each change that failed, then each record that two changes
    /// contradict on, and <c>too_many_previews</c> when the previews of the list need more than
    /// <see cref="MaxPreviews"/> cards. Older previews do not count.
    /// </summary>
    private async Task<IReadOnlyList<ChangeError>> SettleAsync(Guid userId, IReadOnlyList<AiToolCall> changes,
        IReadOnlyList<ChangeResult> results, Func<IReadOnlyList<HeldPreview>>? earlier, IPendingAgentOperationStore store,
        CancellationToken ct)
    {
        var errors = results.Where(result => result.Error is not null).Select(result => result.Error!).ToList();
        if (errors.Count > 0) return errors;
        errors.AddRange(SharedRecordErrors(changes, results, earlier?.Invoke() ?? []));
        if (errors.Count > 0) return errors;
        var atomic = new List<ChangeResult>();
        var separate = new List<ChangeResult>();
        foreach (var result in results.Where(result => result.Preview is not null))
        {
            var stored = await store.GetExecutionAsync(userId, result.Preview!.Id, ct);
            if (stored is not null && AiToolAtomicity.Supports(registry.GetTool(stored.OperationId), stored.Arguments))
                atomic.Add(result);
            else
                separate.Add(result);
        }
        var cards = (atomic.Count >= 2 ? 1 : atomic.Count) + separate.Count;
        if (cards <= MaxPreviews) return [];
        var beyond = separate.Skip(MaxPreviews - (atomic.Count >= 2 ? 1 : atomic.Count)).First();
        return [new(beyond.ChangeId, string.Empty, TooManyPreviews,
            $"One response holds at most {MaxPreviews} previews; this list needs {cards}.")];
    }

    /// <summary>
    /// One error for each change that contradicts an earlier change of the list, or a preview that an earlier list of the
    /// turn holds, on a record. The records come from the previews, so a change that selects by filter is held too. A
    /// record that one change deletes takes no other change of any kind. Two edits do not set the same field of one record. Two
    /// other actions on one record, such as a rename and a skip, are no contradiction. A write that found an earlier preview
    /// of the turn again does not contradict it.
    /// </summary>
    private static IEnumerable<ChangeError> SharedRecordErrors(IReadOnlyList<AiToolCall> changes,
        IReadOnlyList<ChangeResult> results, IReadOnlyList<HeldPreview> earlier)
    {
        var kinds = changes.ToDictionary(change => change.Id, change => change.Name, StringComparer.Ordinal);
        var listed = results.Where(result => result.Preview is not null).Select(result => result.Preview!.Id).ToHashSet();
        var held = earlier.Where(preview => !listed.Contains(preview.Preview.Id))
            .SelectMany(preview => Records(EarlierSource, preview.Kind, preview.Preview))
            .Concat(results.Where(result => result.Preview is not null)
                .SelectMany(result => Records(result.ChangeId, kinds[result.ChangeId], result.Preview!)));
        return held.GroupBy(entry => entry.Item.EntityId!.Value)
            .SelectMany(record => record.SelectMany((later, index) => record.Take(index)
                .Where(first => Contradict(first, later))
                .Take(1)
                .Select(first => (Later: later.Source, Earlier: first.Source, Record: record.Key))))
            .Where(clash => clash.Later != EarlierSource)
            .GroupBy(clash => (clash.Later, clash.Earlier))
            .Select(pair => new ChangeError(pair.Key.Later, "arguments", RecordInTwoChanges,
                pair.Key.Earlier == EarlierSource
                    ? "A preview of an earlier change list of this request already holds these records. Leave them out of this change, or keep each record in one change only."
                    : $"The change {pair.Key.Earlier} already holds these records. Keep each record in one of the two changes only.",
                Candidates: [.. pair.Select(clash => clash.Record.ToString()).Distinct()]));
    }

    private const string EarlierSource = "";

    /// <summary>
    /// The checks of the same-title groups of a list that has no other error: the split check, then the stated delete
    /// numbers (<see cref="DeleteCountErrors"/>). A caller leaves <paramref name="checkedSplits"/> out to run the numbers alone.
    /// </summary>
    private static ChangeError[] GroupErrors(IReadOnlyList<ProposedChange> proposed, IReadOnlyList<AiToolCall> changes,
        IReadOnlyList<ChangeResult> results, IReadOnlyList<HeldPreview> earlier, IReadOnlyList<Habit[]> groups,
        HashSet<Guid>? checkedSplits, IReadOnlyList<string> personMessages, bool countDeletes, IReadOnlyCollection<string> habitTitles)
    {
        ChangeError[] split = checkedSplits is null ? []
            : [.. SplitErrors(changes, results, earlier, groups, checkedSplits, personMessages)];
        if (split.Length > 0 || !countDeletes || personMessages.Count == 0)
            return split;
        return DeleteCountErrors(proposed, Listed(changes, results), earlier, personMessages, habitTitles);
    }

    private static IEnumerable<HeldRecord> Records(string source, string kind, PendingAgentOperation preview) =>
        (preview.Items ?? []).Where(item => item.EntityId is not null).Select(item => new HeldRecord(source, kind, item));

    private static bool Contradict(HeldRecord first, HeldRecord second) =>
        first.Source != second.Source
        && (first.Deletes || second.Deletes
            || first.Edits && second.Edits && first.EditedFields.Intersect(second.EditedFields).Any());

    /// <summary>
    /// The actions that the changes of the list declare, or that a refused list of the turn named (<paramref name="owed"/>),
    /// and that neither the list nor an earlier preview of the turn holds.
    /// </summary>
    private static string[] MissingActions(IReadOnlyList<ProposedChange> changes, IReadOnlyList<HeldPreview> earlier,
        IReadOnlyCollection<string> owed)
    {
        var held = changes.Select(change => change.Kind).Concat(earlier.Select(preview => preview.Kind)).ToArray();
        return [.. changes.SelectMany(change => change.Actions ?? []).Concat(owed).Distinct(StringComparer.Ordinal)
            .Where(action => action != ChangeDeclarations.OtherAction && !held.Any(kind => ChangeDeclarations.HoldsAction(kind, action)))];
    }

    /// <summary>
    /// <paramref name="owed"/>, with <c>edit</c> when the list deletes some habits of one title, keeps others of that title, and a recent message of the
    /// person names that title with a new quantity (<see cref="RenamedTitle"/>). The model can leave the rename out of its
    /// list and of its declaration, so the server owes it. A create can take the new name, so a create owes no edit. A later
    /// list can bring that create, so this edit is derived for each list and is never carried in the owed actions of the turn.
    /// </summary>
    private static IReadOnlyCollection<string> WithNamedRename(IReadOnlyCollection<string> owed,
        IReadOnlyList<ProposedChange> changes, IReadOnlyList<HeldRecord> listed, IReadOnlyList<HeldPreview> earlier,
        IReadOnlyList<Habit[]>? groups, IReadOnlyList<string>? personMessages, IReadOnlyCollection<string>? storedTitles)
    {
        if (groups is null || personMessages is null || storedTitles is null) return owed;
        var creates = changes.SelectMany(change => change.Actions ?? []).Concat(owed).Contains("create")
            || changes.Select(change => change.Kind).Concat(earlier.Select(preview => preview.Kind))
                .Any(kind => ChangeDeclarations.HoldsAction(kind, "create"));
        var deleted = earlier.SelectMany(preview => Records(EarlierSource, preview.Kind, preview.Preview)).Concat(listed)
            .Where(record => record.Deletes).Select(record => record.Item.EntityId!.Value).ToHashSet();
        var renamed = !creates && groups.Any(group =>
            listed.Any(record => record.Deletes && group.Any(habit => habit.Id == record.Item.EntityId))
            && !group.All(habit => deleted.Contains(habit.Id))
            && RenamedTitle.IsNamed(group[0].Title, Recent(personMessages), storedTitles));
        return renamed ? [.. owed, "edit"] : owed;
    }

    /// <summary>
    /// <paramref name="owed"/>, with no <c>create</c> when the list gives a habit another title and no longer declares a create. The model can
    /// declare a create for a new name and then send the rename that the person asked for, and the wrong declaration would refuse each later list.
    /// </summary>
    private static IReadOnlyCollection<string> WithoutRenamedCreate(IReadOnlyCollection<string> owed, IReadOnlyList<ProposedChange> changes,
        IReadOnlyList<HeldRecord> listed) =>
        listed.Any(record => record.Edits && record.EditedFields.Contains("title")) && !changes.Any(change => change.Actions?.Contains("create") == true)
            ? [.. owed.Where(action => action != "create")] : owed;

    /// <summary>
    /// True when the list gives habits of one title a title that a message of the person states as their new name (<see cref="RenamedTitle"/>).
    /// A model that sends this rename can also declare a create for the same new name, so no change call of that create follows.
    /// </summary>
    private static bool RenameGivesTheNewName(IReadOnlyList<HeldRecord> listed, IReadOnlyList<Habit[]>? groups,
        IReadOnlyList<string>? personMessages, IReadOnlyCollection<string>? storedTitles) =>
        groups is not null && personMessages is not null && storedTitles is not null
        && listed.Any(record => record.Edits && record.EditedFields.Contains("title")
            && groups.FirstOrDefault(group => group.Any(habit => habit.Id == record.Item.EntityId)) is { Length: > 0 } group
            && RenamedTitle.IsNamed(group[0].Title, Recent(personMessages), storedTitles));

    /// <summary>The missing actions of a list, with no <c>create</c> when the rename of the list is the new name that the create declares (<see cref="RenameGivesTheNewName"/>).</summary>
    private static string[] WithoutMetCreate(string[] missing, bool newNameGiven) =>
        newNameGiven ? [.. missing.Where(action => action != "create")] : missing;

    private static HeldRecord[] Listed(IReadOnlyList<AiToolCall> changes, IReadOnlyList<ChangeResult> results)
    {
        var kinds = changes.ToDictionary(change => change.Id, change => change.Name, StringComparer.Ordinal);
        return [.. results.Where(result => result.Preview is not null)
            .SelectMany(result => Records(result.ChangeId, kinds[result.ChangeId], result.Preview!))];
    }

    /// <summary>
    /// One error when the list lacks an action that it declares, or that an earlier refused list of the turn named, so a
    /// response that lacks one kind of change never becomes a preview, also when the model drops the kind from its declaration
    /// after a refusal.
    /// </summary>
    private static IEnumerable<ChangeError> MissingActionErrors(IReadOnlyList<ProposedChange> changes, string[] missing, bool keepsList)
    {
        if (missing.Length > 0 && changes.Count > 0)
            yield return new(changes[0].Id, ChangeDeclarations.ActionsArgument, ActionMissing,
                $"{ChangeDeclarations.ActionsArgument} names {string.Join(", ", missing)}, and this response holds no change call of it. "
                + (keepsList ? "The server keeps the other changes of this response. Send one change call for each missing action now."
                    : "Send the whole change list again with one change call for each named action."), Actions: missing);
    }

    /// <summary>
    /// The n of each (n of N) label of the habit index, by the rule of <see cref="SiblingTitleDisambiguator"/>: the
    /// habits of each parent are numbered apart, by exact title, in the app list order.
    /// </summary>
    internal static Dictionary<Guid, int> IndexPlaces(IEnumerable<Habit[]> groups) => groups
        .SelectMany(group => group.Select((habit, index) => (habit.Id, Place: index + 1)))
        .ToDictionary(entry => entry.Id, entry => entry.Place);

    /// <summary>
    /// One error for each change whose preview holds same-title records at other places than the change declares. A place
    /// is the n of the (n of N) label of the habit index.
    /// </summary>
    private static IEnumerable<ChangeError> PlaceErrors(IReadOnlyList<ProposedChange> changes,
        IReadOnlyList<ChangeResult> results, IReadOnlyDictionary<Guid, int> places)
    {
        foreach (var result in results.Where(result => result.Preview is not null))
        {
            if (changes.FirstOrDefault(change => change.Id == result.ChangeId)?.Places is not { Count: > 0 } declared) continue;
            var held = (result.Preview!.Items ?? []).Select(item => item.EntityId is { } id && places.TryGetValue(id, out var place) ? place : (int?)null)
                .OfType<int>().Distinct().Order().ToArray();
            if (held.Length > 0 && !held.SequenceEqual(declared.Distinct().Order()))
                yield return new(result.ChangeId, ChangeDeclarations.PlacesArgument, RecordsNotAtPlaces,
                    $"{ChangeDeclarations.PlacesArgument} names the places {string.Join(", ", declared)}, and the records of this change are at the places {string.Join(", ", held)}. "
                    + "Check the places that the person named, then send the records whose (n of N) label matches them.");
        }
    }

    /// <summary>
    /// A change that declares same-title places, or a delete that declares the places that stay, selects the records at
    /// those places of the one same-title group of the habit index: the code computes the records, never the model. A delete
    /// of the kept places selects the other places of the group. The group is the one that holds the records that the change
    /// names, or the one group that has a record at each declared place. When no group or more than one group fits, or the
    /// change names a record outside the group, the change stays as it is and the check returns its error.
    /// </summary>
    internal static IReadOnlyList<ProposedChange> WithPlacedRecords(IReadOnlyList<ProposedChange> changes, IReadOnlyList<Habit[]>? indexed)
    {
        if (indexed is null || !changes.Any(change => PlacedSelection(change))) return changes;
        var groups = indexed.ToArray();
        return [.. changes.Select(change => PlacedSelection(change) ? WithRecordsAtPlaces(change, groups) : change)];
    }

    private static bool PlacedSelection(ProposedChange change) =>
        ChangeKinds.KindOf(change.Kind) is "bulk_delete_habits" or "bulk_update_habits" or "bulk_update_habit_emojis"
        && (change.Places is { Count: > 0 } || change.KeptPlaces is { Count: > 0 } && IsDelete(change))
        && change.Arguments.ValueKind == JsonValueKind.Object;

    private static bool IsDelete(ProposedChange change) => ChangeKinds.KindOf(change.Kind) == "bulk_delete_habits";

    private static ProposedChange WithRecordsAtPlaces(ProposedChange change, Habit[][] groups)
    {
        var node = JsonNode.Parse(change.Arguments.GetRawText())!.AsObject();
        var named = NamedRecords(node, IsDelete(change));
        var declared = (change.KeptPlaces is { Count: > 0 } && IsDelete(change) ? change.KeptPlaces : change.Places!).Distinct().Order().ToArray();
        var fitting = groups.Where(group => declared[0] >= 1 && declared[^1] <= group.Length).ToArray();
        if (named.Count > 0)
            fitting = [.. fitting.Where(group => named.All(id => group.Any(habit => habit.Id == id)))];
        if (fitting.Length != 1) return change;
        var group = fitting[0];
        var places = change.KeptPlaces is { Count: > 0 } && IsDelete(change)
            ? Enumerable.Range(1, group.Length).Except(declared).ToArray()
            : declared;
        if (places.Length == 0) return change;
        var ids = new JsonArray([.. places.Select(place => (JsonNode)group[place - 1].Id.ToString())]);
        if (IsDelete(change))
        {
            node.Remove("filter");
            node["habit_ids"] = ids;
        }
        else
            node["filter"] = new JsonObject { ["habit_ids"] = ids };
        return change with { Arguments = JsonSerializer.SerializeToElement(node), Places = places };
    }

    /// <summary>
    /// A record that a delete of the list names leaves each edit of the list that also names other records: an edit of a
    /// deleted record changes nothing. An edit that names only deleted records stays, so the list returns its contradiction.
    /// </summary>
    internal static IReadOnlyList<ProposedChange> WithoutDeletedRecords(IReadOnlyList<ProposedChange> changes)
    {
        var deleted = changes.Where(change => IsDelete(change) && change.Arguments.ValueKind == JsonValueKind.Object)
            .SelectMany(change => NamedRecords(JsonNode.Parse(change.Arguments.GetRawText())!.AsObject(), isDelete: true)).ToHashSet();
        return deleted.Count == 0 ? changes : [.. changes.Select(change => WithoutRecords(change, deleted))];
    }

    private static ProposedChange WithoutRecords(ProposedChange change, HashSet<Guid> deleted)
    {
        if (ChangeKinds.KindOf(change.Kind) is not ("bulk_update_habits" or "bulk_update_habit_emojis")
            || change.Arguments.ValueKind != JsonValueKind.Object)
            return change;
        var node = JsonNode.Parse(change.Arguments.GetRawText())!.AsObject();
        var named = NamedRecords(node, isDelete: false);
        var kept = named.Where(id => !deleted.Contains(id)).ToArray();
        if (kept.Length == 0 || kept.Length == named.Count) return change;
        node["filter"]!["habit_ids"] = new JsonArray([.. kept.Select(id => (JsonNode)id.ToString())]);
        return change with { Arguments = JsonSerializer.SerializeToElement(node), Places = null };
    }

    /// <summary>
    /// One <c>check_split</c> error for each same-title group of three or more records that the list splits: it deletes or
    /// edits at least two of them, and it either leaves some of them unchanged or deletes more of them than it edits. The error holds the places that the server
    /// counted, so the model compares them with the request before the person sees a preview. The caller keeps
    /// <paramref name="checkedRecords"/>, so a group returns the error once in a turn and the next list on it is held.
    /// </summary>
    private static IEnumerable<ChangeError> SplitErrors(IReadOnlyList<AiToolCall> changes, IReadOnlyList<ChangeResult> results,
        IReadOnlyList<HeldPreview> earlier, IReadOnlyList<Habit[]> groups, HashSet<Guid> checkedRecords,
        IReadOnlyList<string> personMessages)
    {
        var listed = Listed(changes, results);
        var held = earlier.SelectMany(preview => Records(EarlierSource, preview.Kind, preview.Preview)).Concat(listed).ToArray();
        var deleted = held.Where(record => record.Deletes).Select(record => record.Item.EntityId!.Value).ToHashSet();
        var edited = held.Where(record => record.Edits).Select(record => record.Item.EntityId!.Value).ToHashSet();
        foreach (var group in groups.Where(group => group.Length > 2 && !group.Any(habit => checkedRecords.Contains(habit.Id))))
        {
            var source = listed.FirstOrDefault(record => (record.Deletes || record.Edits) && group.Any(habit => habit.Id == record.Item.EntityId));
            var deletes = PlacesIn(group, deleted.Contains);
            var edits = PlacesIn(group, id => !deleted.Contains(id) && edited.Contains(id));
            var unchanged = group.Length - deletes.Length - edits.Length;
            if (source is null || deletes.Length + edits.Length < 2 || deletes.Length == group.Length
                || unchanged == 0 && deletes.Length <= edits.Length)
                continue;
            checkedRecords.UnionWith(group.Select(habit => habit.Id));
            yield return new(source.Source, string.Empty, CheckSplit,
                $"No preview is held yet. Of the {group.Length} habits titled \"{group[0].Title}\", this list {Part("deletes", deletes)}, {Part("edits", edits)} and "
                + $"{Part("leaves unchanged", PlacesIn(group, id => !deleted.Contains(id) && !edited.Contains(id)))}. "
                + Quote(personMessages)
                + "Compare this with every message of the person in this conversation: how many of them the person wants deleted, how many edited, and which places the person named for each. "
                + "An action that a message asks for and this list leaves out is missing, also when the last message names only part of the request. "
                + "The places that the person keeps are never deleted. When an action is missing, or a count or a place differs, send the corrected whole list, with the change of every action. "
                + "When everything matches, send the same whole list again. Send the changes now, with no question and no text reply.");
        }
    }

    private const int QuotedMessages = 4;
    private const int QuotedLength = 240;

    /// <summary>
    /// The last messages of the person, oldest first, so the model reads the words of the request next to the counts of the
    /// list. A model that checks only the last message forgets an action that an earlier message asked for.
    /// </summary>
    private static string Quote(IReadOnlyList<string> messages)
    {
        var recent = Recent(messages).Select(message => string.Join(' ', message.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Replace('"', '\''))
            .Select(message => message.Length > QuotedLength ? message[..QuotedLength] + "..." : message).ToArray();
        return recent.Length == 0 ? string.Empty
            : $"The person wrote, oldest first: {string.Join(' ', recent.Select(message => $"\"{message}\""))}. ";
    }

    private static IEnumerable<string> Recent(IReadOnlyList<string> messages) =>
        messages.Where(message => !string.IsNullOrWhiteSpace(message)).TakeLast(QuotedMessages);

    private static int[] PlacesIn(Habit[] group, Func<Guid, bool> selects) =>
        [.. group.Select((habit, index) => (habit.Id, Place: index + 1)).Where(entry => selects(entry.Id)).Select(entry => entry.Place)];

    private static string Part(string action, int[] places) =>
        places.Length == 0 ? $"{action} 0" : $"{action} {places.Length} (places {string.Join(", ", places)})";

    private static IReadOnlyList<Guid> NamedRecords(JsonObject arguments, bool isDelete)
    {
        var holder = isDelete ? arguments : arguments["filter"] as JsonObject;
        return holder?["habit_ids"] is JsonArray ids
            ? [.. ids.Select(id => Guid.TryParse(id?.ToString(), out var parsed) ? parsed : Guid.Empty).Where(id => id != Guid.Empty)]
            : [];
    }

    /// <summary>
    /// The one compile flow of the chat round and of the pickList answer. <paramref name="dispatch"/> runs once with the
    /// write call of each change that can run. A list with an error holds nothing: <paramref name="withdraw"/> takes back what
    /// the list prepared. A caller with no ledger of the turn leaves it out, and the store withdraws each preview of the list.
    /// <paramref name="checkedSplits"/> holds the records whose split the model already checked in this turn; a caller with no
    /// model round leaves it out.
    /// <paramref name="earlier"/> reads the previews of the earlier lists of the turn after the writes of this list ran, so a
    /// later list cannot contradict a preview that still waits, and a preview that a write of this list closed is gone.
    /// <paramref name="kept"/> holds the changes of an earlier incomplete list of the turn. Those that this list leaves out join it.
    /// <paramref name="owed"/> holds the actions that a refused list of the turn named. This list holds a change of each of them
    /// or it is refused, so a model that drops an action from its declaration after a refusal does not get a preview of the rest.
    /// <paramref name="personMessages"/> holds the messages of the person, oldest first. A split check quotes them next to its counts.
    /// <paramref name="typedMessage"/> holds what the person typed in this turn, so a card answer with no free text has none.
    /// When it names one end of a list or both, it decides the records of a split (<see cref="AnsweredListEnd"/>), also of a split
    /// that a kept change completes.
    /// With <paramref name="countDeletes"/>, a delete of some of the habits of one title states their number and the words
    /// of the person that give it, and deletes no more (<see cref="DeleteCountErrors"/>). A card answer leaves it out,
    /// because the records that the person chose on the card are the newer choice.
    /// <paramref name="habitTitles"/> holds the title of every habit of the person, one entry for each habit.
    /// <paramref name="storedTitles"/> holds the titles of the habits of the person. With it, a rename that the messages name is
    /// owed (<see cref="WithNamedRename"/>). A caller that asks a question in this response leaves it out.
    /// </summary>
    public async Task<ChangeListOutcome> CompileAsync(Guid userId, IReadOnlyList<ProposedChange> changes, IReadOnlySet<Guid> askRecords,
        Func<IReadOnlyList<AiToolCall>, CancellationToken, Task<IReadOnlyList<ChangeResult>>> dispatch,
        IPendingAgentOperationStore store, CancellationToken ct,
        Func<IReadOnlyList<PendingAgentOperation>, Task>? withdraw = null, IReadOnlyList<ChangeError>? refused = null,
        Func<IReadOnlyList<HeldPreview>>? earlier = null, IReadOnlyList<Habit[]>? indexed = null,
        HashSet<Guid>? checkedSplits = null, IReadOnlyList<ProposedChange>? kept = null,
        IReadOnlyCollection<string>? owed = null, IReadOnlyList<string>? personMessages = null,
        IReadOnlyCollection<string>? storedTitles = null, string? typedMessage = null, bool countDeletes = false,
        IReadOnlyCollection<string>? habitTitles = null)
    {
        changes = WithPlacedRecords(changes, indexed);
        var sent = changes.Count;
        changes = [.. changes, .. KeptChanges.LeftOutOf(changes, kept ?? [])];
        changes = AnsweredListEnd.Apply(OtherMembers.Apply(WithoutDeletedRecords(changes), indexed, personMessages), indexed, typedMessage);
        var check = Check(changes, askRecords, refused);
        var results = await dispatch(check.Runnable, ct);
        ChangeError[] errors =
        [
            .. check.Errors,
            .. await SettleAsync(userId, check.Runnable, results, earlier, store, ct),
            .. PlaceErrors(changes, results, IndexPlaces(indexed ?? []))
        ];
        var held = earlier?.Invoke() ?? [];
        var listed = Listed(check.Runnable, results);
        owed = WithoutRenamedCreate(owed ?? [], changes, listed);
        var required = WithNamedRename(owed, changes, listed, held, indexed, personMessages, storedTitles);
        var newNameGiven = RenameGivesTheNewName(listed, indexed, personMessages, storedTitles);
        var missing = WithoutMetCreate(MissingActions(changes, held, required), newNameGiven);
        errors = [.. errors, .. MissingActionErrors(changes, missing, errors.Length == 0 && KeptChanges.AllPrepared(changes, results))];
        if (errors.Length == 0)
        {
            var listedPreviews = results.Select(result => result.Preview?.Id).ToHashSet();
            errors = GroupErrors(changes, check.Runnable, results,
                [.. (earlier?.Invoke() ?? []).Where(preview => !listedPreviews.Contains(preview.Preview.Id))],
                indexed ?? [], check.Waiting.Count == 0 ? checkedSplits : null, personMessages ?? [], countDeletes, habitTitles ?? []);
        }
        var outcome = new ChangeListOutcome(results, errors, check.Waiting)
        {
            Joined = [.. changes.Skip(sent)],
            Kept = KeptChanges.After(changes, results, errors, kept ?? []),
            Owed = changes.Count == 0 ? [.. owed ?? []] : errors.Length == 0 ? [] : [.. (owed ?? []).Concat(WithoutMetCreate(MissingActions(changes, held, owed ?? []), newNameGiven)).Distinct(StringComparer.Ordinal)]
        };
        if (errors.Length == 0)
            return outcome;
        var prepared = ChangeListOutcome.Prepared(results);
        if (withdraw is not null)
            await withdraw(prepared);
        else
            foreach (var preview in prepared)
                await WithdrawAsync(userId, preview.Id, store);
        return outcome;
    }

    /// <summary>Withdraws a preview that a failed change list prepared.</summary>
    private static async Task WithdrawAsync(Guid userId, Guid pendingOperationId, IPendingAgentOperationStore store)
    {
        if (await store.GetExecutionAsync(userId, pendingOperationId, CancellationToken.None) is { } stored)
            await store.WithdrawAsync(userId, pendingOperationId,
                AgentOperationFingerprint.Compute(stored.OperationId, stored.Arguments.GetRawText()));
    }

    /// <summary>
    /// The typed error of a change whose write tool did not prepare a preview, from the result that the executor gave.
    /// </summary>
    public static ChangeError ErrorOf(string changeId, AgentOperationResult? operation, AiToolCallResult toolResult, string? failureKey)
    {
        var message = toolResult.Error ?? operation?.PolicyReason ?? "The change could not be prepared.";
        var code = operation switch
        {
            { ErrorCode: { Length: > 0 } errorCode } => errorCode,
            { Status: AgentOperationStatus.Denied or AgentOperationStatus.UnsupportedByPolicy, PolicyReason: { Length: > 0 } reason } => reason,
            _ => failureKey ?? InvalidArguments
        };
        return RefusalRepairs.Of(changeId, code, message);
    }

    /// <summary>The record ids that the arguments of a change or of an <c>ask</c> name, also inside JSON-text values.</summary>
    public static IEnumerable<Guid> RecordIds(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => value.EnumerateObject().SelectMany(property => RecordIds(property.Value)),
        JsonValueKind.Array => value.EnumerateArray().SelectMany(RecordIds),
        JsonValueKind.String when value.TryGetGuid(out var id) => [id],
        JsonValueKind.String when value.GetString() is { Length: > 1 } text && text[0] is '{' or '[' => ParsedRecordIds(text),
        _ => []
    };

    private static IEnumerable<Guid> ParsedRecordIds(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            return RecordIds(document.RootElement).ToArray();
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
