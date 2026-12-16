using System.Text.Json;
using Orbit.Application.Chat.Tools.Implementations;

namespace Orbit.Application.Habits.Commands;

/// <summary>
/// Reads the per-habit <c>items</c> of a bulk update. The AI tool, the MCP tool and the HTTP route share it, so each
/// surface takes the same <c>habit_id</c> and <c>updates</c> objects.
/// </summary>
public static class BulkHabitItemParser
{
    public static (IReadOnlyList<BulkHabitItemChanges>? Items, string? Error) Parse(JsonElement items)
    {
        if (items.ValueKind != JsonValueKind.Array || items.GetArrayLength() == 0)
            return (null, "items must be a non-empty array.");

        var parsed = new List<BulkHabitItemChanges>();
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("habit_id", out var idValue)
                || idValue.ValueKind != JsonValueKind.String
                || !Guid.TryParse(idValue.GetString(), out var id))
                return (null, "items contains an invalid habit ID.");
            var (changes, error) = BulkHabitToolArguments.ParseChanges(item);
            if (error is not null || changes is null)
                return (null, error ?? "items requires changes.");
            var (tagIds, tagError) = ParseIds(item, "tag_ids");
            var (goalIds, goalError) = ParseIds(item, "goal_ids");
            var (parentId, parentError) = ParseParent(item);
            var (clearParent, clearError) = ParseClearParent(item);
            var linkError = tagError ?? goalError ?? parentError ?? clearError;
            if (linkError is not null)
                return (null, linkError);
            var parsedItem = new BulkHabitItemChanges(id, changes, tagIds, goalIds, parentId, clearParent);
            if (!parsedItem.HasAnyChange)
                return (null, "items requires changes.");
            parsed.Add(parsedItem);
        }
        return (parsed, null);
    }

    /// <summary>An absent or null list keeps the links. An empty list clears them.</summary>
    private static (IReadOnlyList<Guid>? Ids, string? Error) ParseIds(JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out var values) || values.ValueKind == JsonValueKind.Null)
            return (null, null);
        if (values.ValueKind != JsonValueKind.Array)
            return (null, $"{name} must be an array of IDs.");
        var ids = new List<Guid>();
        foreach (var value in values.EnumerateArray())
        {
            if (value.ValueKind != JsonValueKind.String || !Guid.TryParse(value.GetString(), out var id))
                return (null, $"{name} contains an invalid ID.");
            ids.Add(id);
        }
        return (ids, null);
    }

    private static (Guid? Id, string? Error) ParseParent(JsonElement item)
    {
        if (!item.TryGetProperty("parent_habit_id", out var value) || value.ValueKind == JsonValueKind.Null)
            return (null, null);
        return value.ValueKind == JsonValueKind.String && Guid.TryParse(value.GetString(), out var id)
            ? (id, null)
            : (null, "parent_habit_id must be a habit ID.");
    }

    private static (bool Clear, string? Error) ParseClearParent(JsonElement item)
    {
        if (!item.TryGetProperty("clear_parent", out var value) || value.ValueKind == JsonValueKind.Null)
            return (false, null);
        return value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? (value.GetBoolean(), null)
            : (false, "clear_parent must be a boolean.");
    }
}
