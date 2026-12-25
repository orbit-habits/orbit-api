using System.Text.Json;
using MediatR;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Chat.Tools.Implementations;

public class DuplicateHabitTool(
    IMediator mediator,
    IGenericRepository<Habit> habitRepository) : CheckedAiTool, ITransactionalAiTool
{
    public override string Name => "duplicate_habit";

    public override string Description =>
        "Duplicate a habit with all its properties.";

    public override object GetParameterSchema()
    {
        var habitId = new { type = JsonSchemaTypes.String };
        return new
        {
            type = JsonSchemaTypes.Object,
            properties = new
            {
                habit_id = habitId,
                items = HabitItemsArgument.Schema(new Dictionary<string, object> { ["habit_id"] = habitId }, "habit_id")
            },
            required = Array.Empty<string>()
        };
    }

    protected override async Task<ToolResult> ExecuteCoreAsync(JsonElement args, Guid userId, CancellationToken ct, bool checkOnly)
    {
        if (HabitItemsArgument.Has(args))
            return await ExecuteItemsAsync(args, userId, ct, checkOnly);

        if (!HabitToolHelpers.TryParseHabitId(args, out var habitId))
            return HabitToolHelpers.InvalidHabitIdResult();

        var command = new Orbit.Application.Habits.Commands.DuplicateHabitCommand(userId, habitId);
        if (checkOnly)
            return await ChatToolArgumentCheck.CheckCommandAsync(mediator, command, ct);

        var result = await mediator.Send(command, ct);

        if (result.IsFailure)
            return ToolResult.FromFailure(result);

        var duplicate = await HabitToolHelpers.FindHabitAsync(habitRepository, result.Value, userId, ct);

        return new ToolResult(true, EntityId: result.Value.ToString(), EntityName: duplicate?.Title);
    }

    private async Task<ToolResult> ExecuteItemsAsync(JsonElement args, Guid userId, CancellationToken ct, bool checkOnly)
    {
        var (items, error) = HabitItemsArgument.Read(args, "habit_id");
        if (items is null)
            return new ToolResult(false, Error: error);

        var command = new Orbit.Application.Habits.Commands.BulkDuplicateHabitsCommand(
            userId, [.. items.Select(item => new Orbit.Application.Habits.Commands.BulkDuplicateItem(item.HabitId))]);
        return checkOnly
            ? await ChatToolArgumentCheck.CheckCommandAsync(mediator, command, ct)
            : await BulkItemsToolResult.ExecuteAsync<Orbit.Application.Habits.Commands.BulkDuplicateHabitsCommand,
                Orbit.Application.Habits.Commands.BulkDuplicateResult>(mediator, command, result => result.Results, "Duplicated", ct);
    }
}
