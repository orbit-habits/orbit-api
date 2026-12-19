using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orbit.Application.Common;
using Orbit.Application.Profile.Queries;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Chat;

public sealed record FailedTurn(Guid UserId, string Message, string? Locale, IReadOnlyList<string> ErrorCodes, string? RequestId);

public interface IFailedTurnRecorder
{
    Task RecordAsync(FailedTurn turn);
}

/// <summary>
/// Keeps a failed turn of an account that <see cref="AccountIdsKey"/> names, and of no other account. It writes in its own
/// scope, so nothing that the failed turn left tracked is saved with it, and a write that fails never fails the turn.
/// </summary>
public sealed partial class FailedTurnRecorder(IServiceScopeFactory scopes, IConfiguration configuration,
    TimeProvider clock, ILogger<FailedTurnRecorder> logger) : IFailedTurnRecorder
{
    public const string AccountIdsKey = "FailedTurnCapture:AccountIds";

    public async Task RecordAsync(FailedTurn turn)
    {
        if (!EvalAccountAccess.Contains(configuration[AccountIdsKey], turn.UserId)) return;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var services = scope.ServiceProvider;
            await services.GetRequiredService<IGenericRepository<FailedAiTurn>>().AddAsync(FailedAiTurn.Create(
                turn.UserId, turn.Message, turn.Locale, turn.ErrorCodes, configuration["RENDER_GIT_COMMIT"], turn.RequestId,
                await ExportHabitsAsync(services, turn.UserId), clock.GetUtcNow().UtcDateTime), CancellationToken.None);
            await services.GetRequiredService<IUnitOfWork>().SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception exception)
        {
            LogNotWritten(logger, turn.RequestId, exception.GetType().Name);
        }
    }

    /// <summary>The habits as the account export writes them, each with the parent that places it.</summary>
    private static async Task<string> ExportHabitsAsync(IServiceProvider services, Guid userId)
    {
        var habits = await services.GetRequiredService<IGenericRepository<Habit>>()
            .FindAsync(habit => habit.UserId == userId, CancellationToken.None);
        var ids = habits.Select(habit => habit.Id).ToHashSet();
        var logs = (await services.GetRequiredService<IGenericRepository<HabitLog>>()
                .FindAsync(log => ids.Contains(log.HabitId), CancellationToken.None))
            .GroupBy(log => log.HabitId).ToDictionary(group => group.Key, group => group.OrderBy(log => log.Date).ToList());
        return new JsonArray([.. habits.Select(habit =>
        {
            var row = JsonSerializer.SerializeToNode(ExportUserDataQueryHandler.MapHabit(habit, logs), JsonSerializerOptions.Web)!;
            row["parentHabitId"] = habit.ParentHabitId;
            return row;
        })]).ToJsonString();
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Error,
        Message = "Failed turn of request {RequestId} was not recorded: {ErrorType}")]
    private static partial void LogNotWritten(ILogger logger, string? requestId, string errorType);
}
