using System.Text.Json;
using MediatR;
using Orbit.Application.Common;
using Orbit.Application.Habits.Commands;
using Orbit.Domain.Common;

namespace Orbit.Application.Chat.Tools.Implementations;

/// <summary>
/// The <c>items</c> form of <c>move_habit_parent</c> and <c>move_habit</c>: each item names a habit and its own
/// parent, and one <see cref="BulkMoveHabitParentCommand"/> moves every item.
/// </summary>
internal static class MoveHabitItems
{
    public const string ItemsField = "items";

    public static object ItemsSchema(string parentField) => new
    {
        type = JsonSchemaTypes.Array,
        maxItems = AppConstants.MaxBulkOperationSize,
        items = new
        {
            type = JsonSchemaTypes.Object,
            properties = new Dictionary<string, object>
            {
                ["habit_id"] = new { type = JsonSchemaTypes.String },
                [parentField] = new { type = new[] { JsonSchemaTypes.String, "null" } }
            },
            required = new[] { "habit_id" }
        }
    };

    public static bool HasItems(JsonElement args) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(ItemsField, out _);

    public static (BulkMoveHabitParentCommand? Command, string? Error) Parse(JsonElement args, Guid userId, string parentField)
    {
        if (args.TryGetProperty("habit_id", out _) || args.TryGetProperty(parentField, out _))
            return (null, $"Send either habit_id with {parentField}, or items, never both.");
        if (!args.TryGetProperty(ItemsField, out var items) || items.ValueKind != JsonValueKind.Array
            || items.GetArrayLength() == 0)
            return (null, "items must be a non-empty array.");
        if (items.GetArrayLength() > AppConstants.MaxBulkOperationSize)
            return (null, $"Send at most {AppConstants.MaxBulkOperationSize} items in one call.");

        var targets = new List<BulkMoveHabitParentTarget>();
        var seen = new HashSet<Guid>();
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("habit_id", out var habitElement) || habitElement.ValueKind != JsonValueKind.String
                || !Guid.TryParse(habitElement.GetString(), out var habitId) || habitId == Guid.Empty)
                return (null, "Each item needs a valid habit_id.");
            if (!seen.Add(habitId))
                return (null, $"Each habit_id may appear once in items. {habitId} repeats.");
            Guid? parentId = null;
            if (item.TryGetProperty(parentField, out var parentElement) && parentElement.ValueKind != JsonValueKind.Null)
            {
                if (parentElement.ValueKind != JsonValueKind.String
                    || !Guid.TryParse(parentElement.GetString(), out var parsed) || parsed == Guid.Empty)
                    return (null, $"{parentField} must be a valid habit ID or null.");
                parentId = parsed;
            }
            targets.Add(new BulkMoveHabitParentTarget(habitId, parentId));
        }
        return (new BulkMoveHabitParentCommand(userId, [.. targets.Select(target => target.HabitId)], null, targets), null);
    }

    public static async Task<ToolResult> ExecuteAsync(IMediator mediator, BulkMoveHabitParentCommand command, CancellationToken ct)
    {
        Result<BulkMoveHabitParentResult> result;
        try
        {
            result = await mediator.Send(command, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return new ToolResult(false, Error: "Bulk habit operation failed before any changes were applied.");
        }
        if (result.IsFailure)
            return ToolResult.FromFailure(result);

        var results = result.Value.Results;
        var failed = results.Where(item => item.Status != BulkItemStatus.Success).ToList();
        var counts = BulkUpdateHabitsTool.BuildResult(
            new BulkHabitMutationResult(results.Count - failed.Count, results.Count, failed.Count, failed.Count > 0), "Moved");
        if (failed.Count == 0)
            return counts;
        return counts with
        {
            Payload = new
            {
                applied_count = results.Count - failed.Count,
                total_matched = results.Count,
                skipped_count = failed.Count,
                partial = true,
                unchanged_count = 0,
                failed = failed.Select(item => new { habit_id = item.HabitId, error_code = item.ErrorCode, error = item.Error })
            }
        };
    }
}
