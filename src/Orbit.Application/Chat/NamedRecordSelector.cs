using System.Text.Json;
using System.Text.Json.Nodes;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat;

/// <summary>
/// The selector of a change that states two: a filter that takes every habit, and the ids of the habits that the change means. The
/// ids are the narrower choice, so the change keeps them and drops the filter word. A filter that also holds a tag, a search or another
/// condition stays, and the tool refuses the pair.
/// </summary>
internal static class NamedRecordSelector
{
    public static ProposedChange Narrow(ProposedChange change)
    {
        if (change.Arguments.ValueKind != JsonValueKind.Object || !TakesEveryHabit(change.Arguments))
            return change;
        var node = JsonNode.Parse(change.Arguments.GetRawText())!.AsObject();
        var filter = node["filter"]!.AsObject();
        if (HoldsIds(node))
            node.Remove("filter");
        else if (HoldsIds(filter))
            filter.Remove("all");
        else
            return change;
        return change with { Arguments = JsonSerializer.SerializeToElement(node) };
    }

    private static bool TakesEveryHabit(JsonElement arguments) =>
        arguments.TryGetProperty("filter", out var filter) && filter.ValueKind == JsonValueKind.Object
        && filter.TryGetProperty("all", out var all) && all.ValueKind == JsonValueKind.True
        && filter.EnumerateObject().All(field => field.Name is "all" or "habit_ids"
            || field.Value.ValueKind is JsonValueKind.Null or JsonValueKind.False);

    private static bool HoldsIds(JsonObject holder) => holder["habit_ids"] is JsonArray { Count: > 0 };
}
