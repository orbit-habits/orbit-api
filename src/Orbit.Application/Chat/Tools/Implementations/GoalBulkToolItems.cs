using System.Globalization;
using System.Text.Json;
using MediatR;
using Orbit.Application.Common;
using Orbit.Application.Goals.Commands;
using Orbit.Domain.Common;
using Orbit.Domain.Enums;

namespace Orbit.Application.Chat.Tools.Implementations;

/// <summary>
/// The shared <c>items</c> form of the goal tools. One call carries up to 100 goals and runs one bulk command.
/// </summary>
internal static class GoalBulkToolItems
{
    public static bool HasItems(JsonElement args) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty("items", out var items) && items.ValueKind != JsonValueKind.Null;

    public static object Schema(string tool)
    {
        var (properties, required) = tool switch
        {
            "create_goal" => ((object)new
            {
                title = new { type = JsonSchemaTypes.String },
                description = new { type = JsonSchemaTypes.String },
                target_value = new { type = "number", description = "Target number to reach (default: 1)" },
                unit = new { type = JsonSchemaTypes.String },
                deadline = new { type = JsonSchemaTypes.String, description = "Optional deadline in YYYY-MM-DD format" },
                goal_type = new { type = JsonSchemaTypes.String, @enum = new[] { "Standard", "Streak" } },
                habit_ids = new { type = JsonSchemaTypes.Array, items = new { type = JsonSchemaTypes.String } }
            }, new[] { "title" }),
            "update_goal" => (new
            {
                goal_id = new { type = JsonSchemaTypes.String },
                title = new { type = JsonSchemaTypes.String },
                description = new { type = JsonSchemaTypes.String },
                target_value = new { type = "number" },
                unit = new { type = JsonSchemaTypes.String },
                deadline = new { type = JsonSchemaTypes.String, description = "YYYY-MM-DD deadline" },
                clear_fields = new { type = JsonSchemaTypes.Array, items = new { type = JsonSchemaTypes.String, @enum = new[] { "description", "deadline" } } }
            }, new[] { "goal_id" }),
            "update_goal_progress" => (new
            {
                goal_id = new { type = JsonSchemaTypes.String },
                current_value = new { type = "number", description = "New current progress value" },
                note = new { type = JsonSchemaTypes.String }
            }, new[] { "goal_id", "current_value" }),
            "update_goal_status" => (new
            {
                goal_id = new { type = JsonSchemaTypes.String },
                status = new { type = JsonSchemaTypes.String, @enum = new[] { "Active", "Completed", "Abandoned" } }
            }, new[] { "goal_id", "status" }),
            _ => (new { goal_id = new { type = JsonSchemaTypes.String } }, new[] { "goal_id" })
        };
        return new
        {
            type = JsonSchemaTypes.Array,
            description = $"Many goals in one call, at most {AppConstants.MaxBulkOperationSize}. Use instead of the single arguments, never with them.",
            maxItems = AppConstants.MaxBulkOperationSize,
            items = new { type = JsonSchemaTypes.Object, properties, required }
        };
    }

    public static async Task<ToolResult> RunAsync(
        IMediator mediator, string tool, JsonElement args, Guid userId, bool checkOnly, CancellationToken ct)
    {
        if (SingleFormKeys(tool).Any(key => args.TryGetProperty(key, out var value) && value.ValueKind != JsonValueKind.Null))
            return new ToolResult(false, Error: "Send either the single goal arguments or items, never both.");
        var items = SameSettingsEntries.Expand(tool, args).GetProperty("items");
        if (items.ValueKind != JsonValueKind.Array || items.GetArrayLength() == 0)
            return new ToolResult(false, Error: "items must be a non-empty array.");
        if (items.GetArrayLength() > AppConstants.MaxBulkOperationSize)
            return new ToolResult(false, Error: $"Provide at most {AppConstants.MaxBulkOperationSize} items per call.");

        var (command, error) = Parse(tool, items.EnumerateArray().ToList(), userId);
        if (command is null)
            return new ToolResult(false, Error: error);
        if (checkOnly)
            return await ChatToolArgumentCheck.CheckCommandAsync(mediator, command, ct);

        var result = await mediator.Send(command, ct);
        if (result.IsFailure)
            return ToolResult.FromFailure(result);
        var applied = result.Value.AppliedCount;
        return new ToolResult(applied > 0, EntityName: $"{applied} goals", Payload: result.Value,
            Error: applied > 0 ? null : result.Value.Results.FirstOrDefault()?.Error ?? "No goal changed.");
    }

    /// <summary>The single-form arguments of a tool: the properties that its own item schema names, plus the goal name.</summary>
    private static IEnumerable<string> SingleFormKeys(string tool) =>
        JsonSerializer.SerializeToElement(Schema(tool)).GetProperty("items").GetProperty("properties")
            .EnumerateObject().Select(property => property.Name).Append("goal_name");

    public static async Task<Result> CheckAsync(IMediator mediator, string tool, JsonElement args, Guid userId, CancellationToken ct)
    {
        var result = await RunAsync(mediator, tool, args, userId, checkOnly: true, ct);
        if (result.Success)
            return Result.Success();
        return result.ErrorCode is { } code ? Result.Failure(result.Error!, code) : Result.Failure(result.Error!);
    }

    private static (IRequest<Result<BulkGoalsResult>>? Command, string? Error) Parse(string tool, List<JsonElement> items, Guid userId)
    {
        if (tool == "create_goal")
            return ParseCreate(items, userId);
        var ids = items.Select(item => Guid.TryParse(Text(item, "goal_id"), out var id) ? id : (Guid?)null).ToList();
        if (ids.Any(id => id is null))
            return (null, "Each item requires a valid goal_id GUID.");
        if (tool == "delete_goal")
            return (new BulkDeleteGoalsCommand(userId, ids.Select(id => id!.Value).ToList()), null);

        var updates = new List<BulkGoalUpdateItem>(items.Count);
        for (var index = 0; index < items.Count; index++)
        {
            var item = items[index];
            GoalStatus? status = null;
            if (Text(item, "status") is { } statusText)
            {
                if (!Enum.TryParse<GoalStatus>(statusText, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
                    return (null, "status must be Active, Completed, or Abandoned.");
                status = parsed;
            }

            var clear = item.TryGetProperty("clear_fields", out var clearEl) && clearEl.ValueKind == JsonValueKind.Array
                ? clearEl.EnumerateArray().Select(value => value.GetString()).ToList() : [];
            updates.Add(new BulkGoalUpdateItem(ids[index]!.Value, Text(item, "title"), Text(item, "description"),
                Number(item, "target_value"), Text(item, "unit"), Deadline(item), Number(item, "current_value"),
                Text(item, "note"), status, clear.Contains("description"), clear.Contains("deadline")));
        }

        return (new BulkUpdateGoalsCommand(userId, updates), null);
    }

    private static (IRequest<Result<BulkGoalsResult>>? Command, string? Error) ParseCreate(List<JsonElement> items, Guid userId)
    {
        var creates = new List<BulkGoalCreateItem>(items.Count);
        foreach (var item in items)
        {
            var habitIds = new List<Guid>();
            if (item.TryGetProperty("habit_ids", out var habitsEl) && habitsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var habit in habitsEl.EnumerateArray())
                {
                    if (!Guid.TryParse(habit.ValueKind == JsonValueKind.String ? habit.GetString() : null, out var habitId))
                        return (null, "habit_ids must contain only valid GUID strings.");
                    habitIds.Add(habitId);
                }
            }

            var type = GoalType.Standard;
            if (Text(item, "goal_type") is { } typeText)
                Enum.TryParse(typeText, ignoreCase: true, out type);
            creates.Add(new BulkGoalCreateItem(Text(item, "title") ?? string.Empty, Text(item, "description"),
                Number(item, "target_value") ?? 1m, Text(item, "unit") is { Length: > 0 } unit ? unit : "goal",
                Deadline(item), type, habitIds));
        }

        return (new BulkCreateGoalsCommand(userId, creates), null);
    }

    private static string? Text(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static decimal? Number(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number) ? number : null;

    private static DateOnly? Deadline(JsonElement item) =>
        DateOnly.TryParseExact(Text(item, "deadline"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date : null;
}
