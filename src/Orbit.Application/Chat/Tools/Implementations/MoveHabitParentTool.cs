using System.Text.Json;
using MediatR;
using Orbit.Application.Habits.Commands;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Chat.Tools.Implementations;

public class MoveHabitParentTool(
    IMediator mediator,
    IGenericRepository<Habit> habitRepository) : IAiTool, IArgumentCheckTool, ITransactionalAiTool
{
    public string Name => "move_habit_parent";

    public string Description =>
        "Move a habit to parent_id, or to top-level when null.";

    public object GetParameterSchema() => new
    {
        type = JsonSchemaTypes.Object,
        properties = new
        {
            habit_id = new { type = JsonSchemaTypes.String },
            parent_id = new { type = new[] { JsonSchemaTypes.String, "null" } },
            items = MoveHabitItems.ItemsSchema("parent_id")
        },
        required = Array.Empty<string>()
    };

    public Task<ToolResult> ExecuteAsync(JsonElement args, Guid userId, CancellationToken ct) =>
        ExecuteCoreAsync(args, userId, ct, checkOnly: false);

    public Task<Orbit.Domain.Common.Result> CheckArgumentsAsync(JsonElement args, Guid userId, CancellationToken ct) =>
        ChatToolArgumentCheck.CheckAsync(this, args, () => ExecuteCoreAsync(args, userId, ct, checkOnly: true));

    private async Task<ToolResult> ExecuteCoreAsync(JsonElement args, Guid userId, CancellationToken ct, bool checkOnly)
    {
        if (MoveHabitItems.HasItems(args))
        {
            var (bulk, error) = MoveHabitItems.Parse(args, userId, "parent_id");
            if (bulk is null)
                return new ToolResult(false, Error: error);
            return checkOnly
                ? await ChatToolArgumentCheck.CheckCommandAsync(mediator, bulk, ct)
                : await MoveHabitItems.ExecuteAsync(mediator, bulk, ct);
        }

        if (!args.TryGetProperty("habit_id", out var habitIdEl) ||
            !Guid.TryParse(habitIdEl.GetString(), out var habitId))
            return new ToolResult(false, Error: "habit_id is required and must be a valid GUID.");

        Guid? parentId = null;
        if (args.TryGetProperty("parent_id", out var parentEl) && parentEl.ValueKind == JsonValueKind.String)
        {
            if (!Guid.TryParse(parentEl.GetString(), out var parsedParentId))
                return new ToolResult(false, Error: "parent_id must be a valid GUID when provided.");
            parentId = parsedParentId;
        }

        var habit = await HabitToolHelpers.FindHabitAsync(habitRepository, habitId, userId, ct);
        if (habit is null)
            return HabitToolHelpers.HabitNotFoundResult(habitId);

        var command = new MoveHabitParentCommand(userId, habitId, parentId);
        if (checkOnly)
            return await ChatToolArgumentCheck.CheckCommandAsync(mediator, command, ct);
        var result = await mediator.Send(command, ct);

        if (result.IsFailure)
            return ToolResult.FromFailure(result);

        return new ToolResult(
            true,
            EntityId: habitId.ToString(),
            EntityName: habit.Title);
    }
}
