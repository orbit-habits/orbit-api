using System.Text.Json;
using MediatR;
using Orbit.Application.Habits.Commands;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Chat.Tools.Implementations;

public class MoveHabitTool(
    IMediator mediator,
    IGenericRepository<Habit> habitRepository) : CheckedAiTool, ITransactionalAiTool
{
    public override string Name => "move_habit";

    public override string Description =>
        "Move a habit to new_parent_id, or to top-level when null.";

    public override object GetParameterSchema() => new
    {
        type = JsonSchemaTypes.Object,
        properties = new
        {
            habit_id = new { type = JsonSchemaTypes.String },
            new_parent_id = new { type = new[] { JsonSchemaTypes.String, "null" } },
            items = MoveHabitItems.ItemsSchema("new_parent_id")
        },
        required = Array.Empty<string>()
    };

    protected override async Task<ToolResult> ExecuteCoreAsync(JsonElement args, Guid userId, CancellationToken ct, bool checkOnly)
    {
        if (HabitItemsArgument.Has(args))
            return await MoveHabitItems.RunAsync(mediator, args, userId, "new_parent_id", ct, checkOnly);

        var (habitId, newParentId, error) = MoveHabitItems.ParseSingle(args, "new_parent_id");
        if (error is not null)
            return error;

        var command = new MoveHabitParentCommand(userId, habitId, newParentId);
        if (checkOnly)
            return await ChatToolArgumentCheck.CheckCommandAsync(mediator, command, ct);

        var result = await mediator.Send(command, ct);
        if (result.IsFailure)
            return ToolResult.FromFailure(result);

        var habits = await habitRepository.FindAsync(
            habit => habit.Id == habitId && habit.UserId == userId, ct);
        return new ToolResult(
            true,
            EntityId: habitId.ToString(),
            EntityName: habits.FirstOrDefault()?.Title);
    }
}
