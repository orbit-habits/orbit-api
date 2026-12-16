using System.Text.Json;
using System.Text.Json.Serialization;

namespace Orbit.Api.Mcp.Tools;

/// <summary>One habit with its own changes. <c>updates</c> holds the same fields as the <c>updates</c> of the filter form.</summary>
public sealed record BulkUpdateItemDto(
    [property: JsonPropertyName("habit_id")] string HabitId,
    [property: JsonPropertyName("updates")] JsonElement Updates);

/// <summary>One habit with its own date in YYYY-MM-DD format.</summary>
public sealed record BulkDatedItemDto(
    [property: JsonPropertyName("habit_id")] string HabitId,
    [property: JsonPropertyName("date")] string Date);
