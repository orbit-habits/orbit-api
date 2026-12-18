using System.Text.Json;
using System.Text.Json.Serialization;

namespace Orbit.Api.Mcp.Tools;

/// <summary>
/// One habit with its own changes. <c>updates</c> holds the same fields as the <c>updates</c> of the filter form, such as
/// start_date. <c>tag_ids</c> and <c>goal_ids</c> replace the links of the habit ([] clears them). <c>parent_habit_id</c>
/// moves it under an existing habit and <c>clear_parent</c> makes it a top-level habit.
/// </summary>
public sealed record BulkUpdateItemDto(
    [property: JsonPropertyName("habit_id")] string HabitId,
    [property: JsonPropertyName("updates")] JsonElement Updates,
    [property: JsonPropertyName("tag_ids")] string[]? TagIds = null,
    [property: JsonPropertyName("goal_ids")] string[]? GoalIds = null,
    [property: JsonPropertyName("parent_habit_id")] string? ParentHabitId = null,
    [property: JsonPropertyName("clear_parent")] bool? ClearParent = null);

/// <summary>One habit with its own date in YYYY-MM-DD format.</summary>
public sealed record BulkDatedItemDto(
    [property: JsonPropertyName("habit_id")] string HabitId,
    [property: JsonPropertyName("date")] string Date);
