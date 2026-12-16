using MediatR;
using Orbit.Application.Habits.Commands;
using Orbit.Domain.Common;

namespace Orbit.Application.Chat.Tools.Implementations;

/// <summary>
/// The tool result of an <c>items</c> call. It carries the counts of the bulk tools and, for each failed item,
/// its <c>habit_id</c>, <c>error_code</c> and <c>error</c>, so the model and the MCP caller can name the failed habits.
/// </summary>
internal static class BulkItemsToolResult
{
    public static async Task<ToolResult> ExecuteAsync<TCommand, TResult>(
        IMediator mediator,
        TCommand command,
        Func<TResult, IReadOnlyList<IBulkItemResult>> results,
        string verb,
        CancellationToken ct)
        where TCommand : IRequest<Result<TResult>>
    {
        Result<TResult> result;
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
        return result.IsFailure ? ToolResult.FromFailure(result) : Build(verb, results(result.Value));
    }

    public static ToolResult Build(string verb, IReadOnlyList<IBulkItemResult> results)
    {
        var failed = results.Where(item => item.Status != BulkItemStatus.Success).ToList();
        var counts = BulkUpdateHabitsTool.BuildResult(
            new BulkHabitMutationResult(results.Count - failed.Count, results.Count, failed.Count, failed.Count > 0), verb);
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
