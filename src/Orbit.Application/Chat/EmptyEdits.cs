using System.Text.Json;
using Orbit.Application.Chat.Tools;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat;

/// <summary>
/// The habit edits of a change list that select records and set no field. The model can send such an edit beside the real change, for
/// example beside an undone completion of the same habits. It changes nothing, so it is no change of the list: it prepares no
/// preview, gives no error and does not stop the other changes.
/// </summary>
internal static class EmptyEdits
{
    public const string Status = "nothing_to_change";

    private static readonly string[] Selectors = ["habit_id", "filter", "items"];

    /// <summary>The result that the model gets for an empty edit.</summary>
    public static AiToolCallResult ResultOf(ProposedChange edit) => new(edit.Kind, edit.Id, true, null, null, null, new
    {
        status = Status,
        message = "This edit sets no field, so it changes nothing and it is left out. Do not send it again. Send only the changes that the person asked for."
    });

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
