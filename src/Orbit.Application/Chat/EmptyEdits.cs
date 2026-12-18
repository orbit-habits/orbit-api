using System.Text.Json;
using Orbit.Application.Chat.Tools;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat;

/// <summary>
/// The habit edits of a change list that select records and set no field. The model can send such an edit beside the real change, for
/// example beside an undone completion of the same habits. It changes nothing, so it is no change of the list: it prepares no
/// preview, gives no error and does not stop the other changes. An empty edit with no prepared change beside it is a call that lost its
/// fields: the model gets a typed error that asks for the call again with the fields, so the turn does not end with no change.
/// </summary>
internal static class EmptyEdits
{
    public const string Status = "nothing_to_change";
    public const string AloneCode = "edit_sets_no_field";

    private static readonly string[] Selectors = ["habit_id", "filter", "items"];

    /// <summary>The result that the model gets for an empty edit. <paramref name="leftOut"/> is true when another change of the response was prepared.</summary>
    public static AiToolCallResult ResultOf(ProposedChange edit, bool leftOut) => leftOut
        ? new(edit.Kind, edit.Id, true, null, null, null, new
        {
            status = Status,
            message = "This edit sets no field, so it changes nothing and it is left out. Do not send it again. Send only the changes that the person asked for."
        })
        : new(edit.Kind, edit.Id, false, null, null, AloneCode, new { error = AloneCode, errors = new[] { ErrorOf(edit) } });

    /// <summary>The typed error of an empty edit with no prepared change beside it. It names the fields that its kind takes.</summary>
    public static ChangeError ErrorOf(ProposedChange edit) => new(edit.Id, string.Empty, AloneCode,
        $"This edit selects records and sets no field, so it changes nothing. Send {edit.Kind} again now with each value that the person asked to change: {FieldsOf(edit.Kind)}.");

    private static string FieldsOf(string kind) => kind == "update_habit"
        ? "each field that changes, such as title or emoji, parent_habit_id to move the habit, or clear_fields to clear values"
        : "items with each record's value, or filter with updates for one shared value, parent_habit_id to move the records, or clear_fields inside updates to clear values";

    public static bool IsEmpty(ProposedChange change) =>
        change.Kind is "update_habit" or "bulk_update_habits"
        && change.Arguments.ValueKind == JsonValueKind.Object
        && change.Arguments.EnumerateObject().Any(argument => Selectors.Contains(argument.Name) && argument.Value.ValueKind != JsonValueKind.Null)
        && change.Arguments.EnumerateObject().All(SetsNothing);

    private static bool SetsNothing(JsonProperty argument) => argument.Name switch
    {
        "habit_id" or "filter" => true,
        "items" when argument.Value.ValueKind == JsonValueKind.Array => argument.Value.EnumerateArray().All(item =>
            item.ValueKind == JsonValueKind.Object && item.EnumerateObject().All(SetsNothing)),
        "updates" when argument.Value.ValueKind == JsonValueKind.Object => argument.Value.EnumerateObject().All(SetsNothing),
        "clear_fields" when argument.Value.ValueKind == JsonValueKind.Array => argument.Value.GetArrayLength() == 0,
        "clear_parent" => argument.Value.ValueKind is JsonValueKind.Null or JsonValueKind.False,
        var name => argument.Value.ValueKind == JsonValueKind.Null || name.StartsWith("orbit_", StringComparison.Ordinal)
    };
}
