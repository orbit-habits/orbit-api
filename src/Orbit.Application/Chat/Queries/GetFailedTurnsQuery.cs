using System.Text.Json;
using MediatR;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Chat.Queries;

public sealed record FailedTurnRecord(Guid Id, DateTime CreatedAtUtc, string Message, string? Locale,
    IReadOnlyList<string> ErrorCodes, string? ApiCommit, string? RequestId, JsonElement Habits);

public sealed record GetFailedTurnsResponse(IReadOnlyList<FailedTurnRecord> Items, bool HasMore);

/// <summary>
/// Reads the failed turns recorded after <paramref name="After"/>, oldest first, at most <see cref="PageSize"/> of them.
/// While <see cref="GetFailedTurnsResponse.HasMore"/> is true, the time of the last record reads the next page.
/// </summary>
public sealed record GetFailedTurnsQuery(DateTimeOffset After) : IRequest<Result<GetFailedTurnsResponse>>
{
    public const int PageSize = 50;
}

public sealed class GetFailedTurnsQueryHandler(IGenericRepository<FailedAiTurn> failedTurns)
    : IRequestHandler<GetFailedTurnsQuery, Result<GetFailedTurnsResponse>>
{
    public async Task<Result<GetFailedTurnsResponse>> Handle(
        GetFailedTurnsQuery request, CancellationToken cancellationToken)
    {
        var after = request.After.UtcDateTime;
        var (turns, total) = await failedTurns.FindPagedAsync(
            turn => turn.CreatedAtUtc > after,
            query => query.OrderBy(turn => turn.CreatedAtUtc).ThenBy(turn => turn.Id),
            page: 1, GetFailedTurnsQuery.PageSize, cancellationToken: cancellationToken);
        return Result.Success(new GetFailedTurnsResponse([.. turns.Select(Map)], total > turns.Count));
    }

    private static FailedTurnRecord Map(FailedAiTurn turn) => new(turn.Id, turn.CreatedAtUtc, turn.Message, turn.Locale,
        turn.ErrorCodes.Split(',', StringSplitOptions.RemoveEmptyEntries), turn.ApiCommit, turn.RequestId,
        JsonSerializer.Deserialize<JsonElement>(turn.HabitsJson));
}
