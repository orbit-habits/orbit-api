using System.Text.Json;
using MediatR;
using Orbit.Application.Habits.Commands;
using Orbit.Domain.Common;

namespace Orbit.Application.Chat.Tools.Implementations;

public sealed class UndoSkipHabitTool(IMediator mediator) : IAiTool, IArgumentCheckTool, ITransactionalAiTool
{
    public string Name => "undo_skip_habit";
    public string Description => "Undo skip_id, restoring its schedule and removing its log. Refuses if the habit changed afterward. Safe to repeat.";

    public object GetParameterSchema()
    {
        var habitId = new { type = JsonSchemaTypes.String };
        var skipId = new { type = JsonSchemaTypes.String, description = "Skip ID returned by skip_habit" };
        return new
        {
            type = JsonSchemaTypes.Object,
            properties = new
            {
                habit_id = habitId,
                skip_id = skipId,
                items = HabitItemsArgument.Schema(
                    new Dictionary<string, object> { ["habit_id"] = habitId, ["skip_id"] = skipId }, "habit_id", "skip_id")
            },
            required = Array.Empty<string>()
        };
    }

    public Task<ToolResult> ExecuteAsync(JsonElement args, Guid userId, CancellationToken ct) =>
        ExecuteCoreAsync(args, userId, ct, checkOnly: false);

    public Task<Orbit.Domain.Common.Result> CheckArgumentsAsync(JsonElement args, Guid userId, CancellationToken ct) =>
        ChatToolArgumentCheck.CheckAsync(this, args, () => ExecuteCoreAsync(args, userId, ct, checkOnly: true));

    private async Task<ToolResult> ExecuteCoreAsync(JsonElement args, Guid userId, CancellationToken ct, bool checkOnly)
    {
        if (HabitItemsArgument.Has(args))
            return await ExecuteItemsAsync(args, userId, ct, checkOnly);

        if (!HabitToolHelpers.TryParseHabitId(args, out var habitId))
            return HabitToolHelpers.InvalidHabitIdResult();
        if (!args.TryGetProperty("skip_id", out var skipElement)
            || skipElement.ValueKind != JsonValueKind.String
            || !Guid.TryParse(skipElement.GetString(), out var skipId) || skipId == Guid.Empty)
            return new ToolResult(false, Error: "Invalid skip_id.");

        var command = new UndoSkipHabitCommand(userId, habitId, skipId);
        if (checkOnly)
            return await ChatToolArgumentCheck.CheckCommandAsync(mediator, command, ct);
        var result = await mediator.Send(command, ct);
        return result.IsSuccess ? new ToolResult(true, EntityId: habitId.ToString()) : ToolResult.FromFailure(result);
    }

    private async Task<ToolResult> ExecuteItemsAsync(JsonElement args, Guid userId, CancellationToken ct, bool checkOnly)
    {
        var (items, error) = HabitItemsArgument.Read(args, "habit_id", "skip_id");
        if (items is null)
            return new ToolResult(false, Error: error);
        if (items.Any(item => !HabitItemsArgument.TryGuid(item.Element, "skip_id", out _)))
            return new ToolResult(false, Error: "Each item needs a valid skip_id.");

        var command = new BulkUndoSkipHabitsCommand(userId, [.. items.Select(item =>
            new BulkUndoSkipItem(item.HabitId, Guid.Parse(item.Element.GetProperty("skip_id").GetString()!)))]);
        return checkOnly
            ? await ChatToolArgumentCheck.CheckCommandAsync(mediator, command, ct)
            : await BulkUpdateHabitsTool.ExecuteInChunksAsync(
                command.Items,
                (chunk, token) => mediator.Send(command with { Items = chunk }, token),
                result => result.Results.Count(item => item.Status == BulkItemStatus.Success),
                "Undid the skip of",
                ct);
    }
}
