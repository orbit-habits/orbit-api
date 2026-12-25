using System.Text.Json;
using MediatR;
using Orbit.Application.Common;
using Orbit.Application.Habits.Commands;

namespace Orbit.Application.Chat.Tools.Implementations;

/// <summary>
/// The <c>items</c> form of <c>move_habit_parent</c> and <c>move_habit</c>: each item names a habit and its own
/// parent, and one <see cref="BulkMoveHabitParentCommand"/> moves every item.
/// </summary>
internal static class MoveHabitItems
{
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

    /// <summary>Checks or runs the <c>items</c> form of a call.</summary>
    public static async Task<ToolResult> RunAsync(
        IMediator mediator, JsonElement args, Guid userId, string parentField, CancellationToken ct, bool checkOnly)
    {
        var (command, error) = Parse(args, userId, parentField);
        if (command is null)
            return new ToolResult(false, Error: error);
        return checkOnly
            ? await ChatToolArgumentCheck.CheckCommandAsync(mediator, command, ct)
            : await BulkItemsToolResult.ExecuteAsync<BulkMoveHabitParentCommand, BulkMoveHabitParentResult>(
                mediator, command, result => result.Results, "Moved", ct);
    }

    /// <summary>Reads the form that names one habit. A missing or null parent means top-level.</summary>
    public static (Guid HabitId, Guid? ParentId, ToolResult? Error) ParseSingle(JsonElement args, string parentField)
    {
        if (!HabitToolHelpers.TryParseHabitId(args, out var habitId))
            return (habitId, null, HabitToolHelpers.InvalidHabitIdResult());
        if (!args.TryGetProperty(parentField, out var parentElement) || parentElement.ValueKind != JsonValueKind.String)
            return (habitId, null, null);
        return Guid.TryParse(parentElement.GetString(), out var parentId)
            ? (habitId, parentId, null)
            : (habitId, null, new ToolResult(false, Error: $"{parentField} must be a valid GUID when provided."));
    }

    private static (BulkMoveHabitParentCommand? Command, string? Error) Parse(JsonElement args, Guid userId, string parentField)
    {
        if (args.TryGetProperty("habit_id", out _) || args.TryGetProperty(parentField, out _))
            return (null, $"Send either habit_id with {parentField}, or items, never both.");
        var (items, error) = HabitItemsArgument.Read(args, uniqueHabits: true);
        if (items is null)
            return (null, error);

        var targets = new List<BulkMoveHabitParentTarget>();
        foreach (var (habitId, item) in items)
        {
            Guid? parentId = null;
            if (item.TryGetProperty(parentField, out var parentElement) && parentElement.ValueKind != JsonValueKind.Null)
            {
                if (!HabitItemsArgument.TryGuid(item, parentField, out var parsed))
                    return (null, $"{parentField} must be a valid habit ID or null.");
                parentId = parsed;
            }
            targets.Add(new BulkMoveHabitParentTarget(habitId, parentId));
        }
        return (new BulkMoveHabitParentCommand(userId, [.. targets.Select(target => target.HabitId)], null, targets), null);
    }
}
