using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Orbit.Domain.Common;
using MediatR;
using Orbit.Application.Common;
using Orbit.Application.Habits.Commands;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Chat.Tools.Implementations;

public sealed class BulkSkipHabitsTool(
    IMediator mediator,
    IGenericRepository<Habit> habitRepository,
    IUserDateService userDateService,
    BulkHabitReplayPlanner replayPlanner) : IAiTool, IArgumentCheckTool, ITransactionalAiTool
{
    public string Name => "bulk_skip_habits";

    public string Description =>
        "Skip one occurrence of each requested habit (skip, pular) in one preview; to_date sends them to one day once, pattern kept. "
        + "Never logs or deletes. Resolve IDs or a filter first; a lookup alone does not skip. Other edits use their matching tools this round.";

    internal const string ToDateField = "to_date";

    public object GetParameterSchema()
    {
        var schema = JsonSerializer.SerializeToNode(BulkHabitToolArguments.ActionFilterSchema(
            "Habit IDs instead of filter.",
            "YYYY-MM-DD, default today."))!.AsObject();
        schema["properties"]![ToDateField] = JsonSerializer.SerializeToNode(new
        {
            type = new[] { JsonSchemaTypes.String, "null" }
        });
        return schema;
    }

    /// <summary>The chosen day of a move, null when the call sends no day, or an error for a value that is not a day.</summary>
    internal static (DateOnly? ToDate, string? Error) ParseToDate(JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(ToDateField, out var value)
            || value.ValueKind == JsonValueKind.Null)
            return (null, null);
        return value.ValueKind == JsonValueKind.String
            && DateOnly.TryParseExact(value.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var toDate)
            ? (toDate, null)
            : (null, "to_date must use YYYY-MM-DD format.");
    }

    public async Task<Orbit.Domain.Common.Result> CheckArgumentsAsync(JsonElement args, Guid userId, CancellationToken ct)
    {
        var (toDate, toDateError) = ParseToDate(args);
        if (toDateError is not null)
            return Orbit.Domain.Common.Result.Failure(toDateError);
        IReadOnlyList<BulkSkipItem> items;
        if (args.TryGetProperty("revised_items", out _))
        {
            var (revised, error) = BulkHabitToolArguments.ParseRevisedDatedItems(args);
            if (error is not null)
                return Orbit.Domain.Common.Result.Failure(error);
            items = revised!.Select(value => new BulkSkipItem(value.HabitId, value.Date, ToDate: toDate)).ToList();
        }
        else
        {
            var (filter, error) = BulkHabitToolArguments.ParseActionFilter(args);
            if (error is not null)
                return Orbit.Domain.Common.Result.Failure(error);
            var habits = await BulkHabitSelection.LoadAsync(habitRepository, userId, filter!, ct);
            var date = JsonArgumentParser.ParseDateOnly(args, "date") ?? await userDateService.GetUserTodayAsync(userId, ct);
            items = habits.Select(h => new BulkSkipItem(h.Id, date, ToDate: toDate)).ToList();
        }
        if (items.Count == 0)
            return Orbit.Domain.Common.Result.Failure("No matching habits found.");
        Orbit.Domain.Common.Result? generalRejection = null;
        var hasEligibleChunk = false;
        foreach (var chunk in items.Chunk(Orbit.Application.Common.AppConstants.MaxBulkOperationSize))
        {
            var result = await mediator.Send(new CheckChatCommandQuery(new BulkSkipHabitsCommand(userId, chunk)), ct);
            if (result.ErrorCode == DomainErrors.CannotSkipGeneralHabit.Code)
                generalRejection = result;
            else if (result.IsFailure)
                return result;
            else
                hasEligibleChunk = true;
        }
        return hasEligibleChunk ? Orbit.Domain.Common.Result.Success()
            : generalRejection ?? Orbit.Domain.Common.Result.Success();
    }

    public async Task<ToolResult> ExecuteAsync(JsonElement args, Guid userId, CancellationToken ct)
    {
        var (toDate, toDateError) = ParseToDate(args);
        if (toDateError is not null)
            return new ToolResult(false, Error: toDateError);
        var outcomes = new List<BulkSkipItemResult>();
        if (args.TryGetProperty("revised_items", out _))
        {
            var (revised, revisedError) = BulkHabitToolArguments.ParseRevisedDatedItems(args);
            if (revisedError is not null)
                return new ToolResult(false, Error: revisedError);
            var revisedResult = await BulkUpdateHabitsTool.ExecuteInChunksAsync(
                revised!.Select(item => new BulkSkipItem(item.HabitId, item.Date, ToDate: toDate)).ToList(),
                (items, token) => ExecuteChunkAsync(userId, items, outcomes, token),
                result => result.Results.Count(item => item.Status == BulkItemStatus.Success),
                "Skipped", ct);
            return WithItemRejections(revisedResult, outcomes);
        }

        var result = await replayPlanner.ExecuteAsync(
            args, userId, habitRepository, userDateService, typeof(BulkSkipHabitsCommand).FullName!,
            (id, date) => new BulkSkipItem(id, date, ToDate: toDate),
            (items, cancellationToken) => ExecuteChunkAsync(userId, items, outcomes, cancellationToken),
            result => result.Results.Count(item => item.Status == BulkItemStatus.Success),
            "Skipped",
            "No matching habits found to skip.",
            ct);
        return WithItemRejections(result, outcomes);
    }

    private async Task<Result<BulkSkipResult>> ExecuteChunkAsync(Guid userId, IReadOnlyList<BulkSkipItem> items,
        List<BulkSkipItemResult> outcomes, CancellationToken ct)
    {
        var result = await mediator.Send(new BulkSkipHabitsCommand(userId, items), ct);
        if (result.IsSuccess)
        {
            var offset = outcomes.Count;
            outcomes.AddRange(result.Value.Results.Select(item => item with { Index = offset + item.Index }));
        }
        return result;
    }

    /// <summary>
    /// Adds the reason of each failed item to the result, and fails the tool with the item code when no item
    /// was skipped, so the model reads why. A General habit rejection names the cause first.
    /// </summary>
    private static ToolResult WithItemRejections(ToolResult result, IReadOnlyList<BulkSkipItemResult> outcomes)
    {
        var failed = outcomes.Where(item => item.Status != BulkItemStatus.Success).ToList();
        if (failed.Count == 0)
            return result;

        var payload = JsonSerializer.SerializeToNode(result.Payload)?.AsObject() ?? new JsonObject();
        payload["results"] = JsonSerializer.SerializeToNode(outcomes.Select(item => new
        {
            index = item.Index,
            status = item.Status,
            habit_id = item.HabitId,
            error = item.Error,
            error_code = item.ErrorCode
        }));
        var noneApplied = result.Success && failed.Count == outcomes.Count;
        var reason = failed.FirstOrDefault(item => item.ErrorCode == DomainErrors.CannotSkipGeneralHabit.Code) ?? failed[0];
        return result with
        {
            Success = result.Success && !noneApplied,
            Error = noneApplied ? reason.Error ?? ErrorMessages.MutationFailed.Message : result.Error,
            ErrorCode = noneApplied ? reason.ErrorCode ?? ErrorMessages.MutationFailed.Code : result.ErrorCode,
            Payload = payload
        };
    }
}
