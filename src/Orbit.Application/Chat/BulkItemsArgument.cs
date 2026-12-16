using System.Text.Json;
using System.Text.Json.Nodes;

namespace Orbit.Application.Chat;

/// <summary>
/// The array of per-habit items of <c>bulk_update_habits</c> and <c>bulk_reschedule_habits</c>. Another bulk operation
/// keeps its own array name.
/// </summary>
public static class BulkItemsArgument
{
    public const string Name = "items";

    /// <summary>
    /// The name that a pending operation stored before the rename. Delete it, and each read of it, after the last such
    /// pending operation expires.
    /// </summary>
    public const string StoredName = "revised_items";

    public static bool Applies(string? operationId) => operationId is "bulk_update_habits" or "bulk_reschedule_habits";

    public static bool TryGet(string? operationId, JsonElement arguments, out JsonElement items)
    {
        items = default;
        return arguments.ValueKind == JsonValueKind.Object
            && (Applies(operationId) && arguments.TryGetProperty(Name, out items) || arguments.TryGetProperty(StoredName, out items));
    }

    public static string WriteName(string? operationId) => Applies(operationId) ? Name : StoredName;

    public static JsonArray? Get(string? operationId, JsonObject root) =>
        (Applies(operationId) ? root[Name] as JsonArray : null) ?? root[StoredName] as JsonArray;

    public static void Set(string? operationId, JsonObject root, JsonArray items)
    {
        root.Remove(StoredName);
        root[WriteName(operationId)] = items;
    }
}
