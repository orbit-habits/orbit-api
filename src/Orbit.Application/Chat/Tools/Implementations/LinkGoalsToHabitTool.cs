using System.Text.Json;
using MediatR;
using Orbit.Application.Habits.Commands;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Chat.Tools.Implementations;

public class LinkGoalsToHabitTool(
    IMediator mediator,
    IGenericRepository<Habit> habitRepository) : IAiTool, IArgumentCheckTool, ITransactionalAiTool
{
    public string Name => "link_goals_to_habit";

    public string Description =>
        "Replace a habit's goal links. Pass the full desired goal list.";

    public object GetParameterSchema()
    {
        var habitId = new { type = JsonSchemaTypes.String };
        var goalIds = new
        {
            type = JsonSchemaTypes.Array,
            description = "IDs of goals to link to the habit. Replaces all existing links.",
            items = new { type = JsonSchemaTypes.String }
        };
        return new
        {
            type = JsonSchemaTypes.Object,
            properties = new
            {
                habit_id = habitId,
                goal_ids = goalIds,
                items = HabitItemsArgument.Schema(
                    new Dictionary<string, object> { ["habit_id"] = habitId, ["goal_ids"] = new { type = JsonSchemaTypes.Array, items = goalIds.items } },
                    "habit_id", "goal_ids")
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

        if (!args.TryGetProperty("habit_id", out var habitIdEl) ||
            !Guid.TryParse(habitIdEl.GetString(), out var habitId))
            return new ToolResult(false, Error: "habit_id is required and must be a valid GUID.");

        if (!args.TryGetProperty("goal_ids", out var goalIdsEl) || goalIdsEl.ValueKind != JsonValueKind.Array)
            return new ToolResult(false, Error: "goal_ids is required and must be an array.");

        var habit = await HabitToolHelpers.FindHabitAsync(habitRepository, habitId, userId, ct);
        if (habit is null)
            return HabitToolHelpers.HabitNotFoundResult(habitId);

        var goalIds = JsonArgumentParser.ParseGuidArray(args, "goal_ids") ?? new List<Guid>();

        var command = new LinkGoalsToHabitCommand(userId, habitId, goalIds);
        if (checkOnly)
            return await ChatToolArgumentCheck.CheckCommandAsync(mediator, command, ct);

        var result = await mediator.Send(command, ct);

        if (result.IsFailure)
            return ToolResult.FromFailure(result);

        return new ToolResult(true, EntityId: habitId.ToString(), EntityName: habit.Title);
    }

    private async Task<ToolResult> ExecuteItemsAsync(JsonElement args, Guid userId, CancellationToken ct, bool checkOnly)
    {
        var (items, error) = HabitItemsArgument.Read(args, uniqueHabits: true, "habit_id", "goal_ids");
        if (items is null)
            return new ToolResult(false, Error: error);

        var targets = new List<BulkLinkGoalsItem>();
        foreach (var item in items)
        {
            if (!item.Element.TryGetProperty("goal_ids", out var goalIds) || goalIds.ValueKind != JsonValueKind.Array)
                return new ToolResult(false, Error: "Each item needs a goal_ids array.");
            targets.Add(new BulkLinkGoalsItem(item.HabitId, JsonArgumentParser.ParseGuidArray(item.Element, "goal_ids") ?? []));
        }

        var command = new BulkLinkGoalsToHabitsCommand(userId, targets);
        return checkOnly
            ? await ChatToolArgumentCheck.CheckCommandAsync(mediator, command, ct)
            : await BulkItemsToolResult.ExecuteAsync<BulkLinkGoalsToHabitsCommand, BulkLinkGoalsResult>(
                mediator, command, result => result.Results, "Linked goals to", ct);
    }
}
