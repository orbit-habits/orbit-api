using System.Text.Json;
using MediatR;
using Orbit.Application.Habits.Commands;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Chat.Tools.Implementations;

public class MoveHabitParentTool(
    IMediator mediator,
    IGenericRepository<Habit> habitRepository) : CheckedAiTool, ITransactionalAiTool
{
    public override string Name => "move_habit_parent";

    public override string Description =>
        "Move a habit to parent_id, or to top-level when null.";

    public override object GetParameterSchema() => new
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

    protected override async Task<ToolResult> ExecuteCoreAsync(JsonElement args, Guid userId, CancellationToken ct, bool checkOnly)
    {
        if (HabitItemsArgument.Has(args))
            return await MoveHabitItems.RunAsync(mediator, args, userId, "parent_id", ct, checkOnly);

        var (habitId, parentId, error) = MoveHabitItems.ParseSingle(args, "parent_id");
        if (error is not null)
            return error;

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
