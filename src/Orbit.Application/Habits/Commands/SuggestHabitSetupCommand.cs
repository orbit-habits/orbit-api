using System.Diagnostics;
using MediatR;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Orbit.Application.Common;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Common;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Application.Habits.Commands;

public record SuggestHabitSetupCommand(
    Guid UserId,
    string Title,
    string Language) : IRequest<Result<HabitSetupSuggestion>>;

public partial class SuggestHabitSetupCommandHandler(
    IPayGateService payGate,
    IHabitSuggestionService suggestionService,
    IUnitOfWork unitOfWork,
    IMemoryCache cache,
    ILogger<SuggestHabitSetupCommandHandler> logger)
    : IRequestHandler<SuggestHabitSetupCommand, Result<HabitSetupSuggestion>>
{
    public async Task<Result<HabitSetupSuggestion>> Handle(
        SuggestHabitSetupCommand request, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var language = string.IsNullOrWhiteSpace(request.Language) ? "en" : request.Language;

        if (HabitSetupSuggestionCache.TryGet(cache, request.UserId, request.Title, language, out var cached))
        {
            LogTiming(logger, "cache", 0, ElapsedMilliseconds(started));
            return Result.Success(cached);
        }

        var reservation = await payGate.TryConsumeAiMessage(
            request.UserId,
            unitOfWork,
            cancellationToken);
        if (reservation.IsFailure)
            return reservation.PropagateError<HabitSetupSuggestion>();

        var suggestionStarted = Stopwatch.GetTimestamp();
        var suggestionResult = await suggestionService.SuggestSetupAsync(
            request.Title, language, cancellationToken);
        var suggestionMs = ElapsedMilliseconds(suggestionStarted);
        if (suggestionResult.IsFailure)
        {
            LogTiming(logger, "failed", suggestionMs, ElapsedMilliseconds(started));
            return suggestionResult;
        }

        HabitSetupSuggestionCache.Set(cache, request.UserId, request.Title, language, suggestionResult.Value);
        LogTiming(logger, "ai", suggestionMs, ElapsedMilliseconds(started));

        return suggestionResult;
    }

    private static long ElapsedMilliseconds(long started) =>
        (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;

    [LoggerMessage(Level = LogLevel.Information, Message = "Habit setup suggestion outcome {OutcomeCode} suggestion {SuggestionMs} latency {LatencyMs}")]
    private static partial void LogTiming(ILogger logger, string outcomeCode, long suggestionMs, long latencyMs);
}
