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
            if (error is not null || changes is null || !changes.HasAnyChange)
                return (null, error ?? "items requires changes.");
            parsed.Add(new BulkHabitItemChanges(id, changes));
        }
        return (parsed, null);
    }
}
