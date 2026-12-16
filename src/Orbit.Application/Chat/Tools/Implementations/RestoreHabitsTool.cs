using System.Text.Json;
using MediatR;
using Orbit.Application.Common;
using Orbit.Application.Habits.Commands;
using Orbit.Domain.Common;

namespace Orbit.Application.Chat.Tools.Implementations;

public sealed class RestoreHabitsTool(IMediator mediator) : IAiTool, IArgumentCheckTool, ITransactionalAiTool
{
    public string Name => "restore_habits";

    public string Description =>
        "Restore deleted habits with the sub-habits that the same delete removed. One call restores up to 100 habits.";

    public object GetParameterSchema() => new
    {
        type = JsonSchemaTypes.Object,
        properties = new
        {
            habit_ids = new
            {
                type = JsonSchemaTypes.Array,
                items = new { type = JsonSchemaTypes.String },
                maxItems = AppConstants.MaxBulkOperationSize
            }
        },
        required = new[] { "habit_ids" }
    };

    public Task<Result> CheckArgumentsAsync(JsonElement args, Guid userId, CancellationToken ct) =>
        ChatToolArgumentCheck.CheckAsync(this, args, async () =>
        {
            var (command, error) = Parse(args, userId);
            return command is null
                ? new ToolResult(false, Error: error)
                : await ChatToolArgumentCheck.CheckCommandAsync(mediator, command, ct);
        });

    public async Task<ToolResult> ExecuteAsync(JsonElement args, Guid userId, CancellationToken ct)
    {
        var (command, error) = Parse(args, userId);
        if (command is null)
            return new ToolResult(false, Error: error);

        return await BulkUpdateHabitsTool.ExecuteInChunksAsync(
            command.HabitIds,
            (_, cancellationToken) => mediator.Send(command, cancellationToken),
            result => result.Results.Count(item => item.Status == BulkItemStatus.Success),
            "Restored",
            ct);
    }

    private static (BulkRestoreHabitsCommand? Command, string? Error) Parse(JsonElement args, Guid userId)
    {
        if (args.ValueKind != JsonValueKind.Object
            || !args.TryGetProperty("habit_ids", out var idsElement)
            || idsElement.ValueKind != JsonValueKind.Array
            || idsElement.GetArrayLength() == 0)
            return (null, "habit_ids must be a non-empty array of habit IDs.");
        if (idsElement.GetArrayLength() > AppConstants.MaxBulkOperationSize)
            return (null, $"Send at most {AppConstants.MaxBulkOperationSize} habit IDs in one call.");

        var ids = new List<Guid>();
        foreach (var item in idsElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || !Guid.TryParse(item.GetString(), out var id) || id == Guid.Empty)
                return (null, "habit_ids must contain only valid habit IDs.");
            ids.Add(id);
        }
        return (new BulkRestoreHabitsCommand(userId, ids), null);
    }
}
