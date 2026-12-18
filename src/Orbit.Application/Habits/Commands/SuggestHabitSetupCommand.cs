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
    string Language,
    string? Stage = null) : IRequest<Result<HabitSetupSuggestion>>;

/// <summary>
/// The values of the suggest-setup <c>stage</c> field. A request without a stage asks for the whole setup.
/// </summary>
public static class HabitSetupStages
{
    public const string Schedule = "schedule";
    public const string Details = "details";
}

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
        var stage = request.Stage ?? "full";
        var scheduleOnly = request.Stage == HabitSetupStages.Schedule;

        if (HabitSetupSuggestionCache.TryGet(cache, request.UserId, request.Title, language, out var cached)
            || (scheduleOnly && HabitSetupSuggestionCache.TryGetSchedule(
                cache, request.UserId, request.Title, language, out cached)))
        {
            LogTiming(logger, stage, "cache", 0, ElapsedMilliseconds(started));
            return Result.Success(cached);
        }

        var reservation = await payGate.TryConsumeAiMessage(
            request.UserId,
            unitOfWork,
            cancellationToken);
        if (reservation.IsFailure)
            return reservation.PropagateError<HabitSetupSuggestion>();

        var suggestionStarted = Stopwatch.GetTimestamp();
        var suggestionResult = scheduleOnly
            ? await suggestionService.SuggestScheduleAsync(request.Title, language, cancellationToken)
            : await suggestionService.SuggestSetupAsync(request.Title, language, cancellationToken);
        var suggestionMs = ElapsedMilliseconds(suggestionStarted);
        if (suggestionResult.IsFailure)
        {
            LogTiming(logger, stage, "failed", suggestionMs, ElapsedMilliseconds(started));
            return suggestionResult;
        }

        if (scheduleOnly)
            HabitSetupSuggestionCache.SetSchedule(cache, request.UserId, request.Title, language, suggestionResult.Value);
        else
            HabitSetupSuggestionCache.Set(cache, request.UserId, request.Title, language, suggestionResult.Value);

        LogTiming(logger, stage, "ai", suggestionMs, ElapsedMilliseconds(started));

        return suggestionResult;
    }

    private static long ElapsedMilliseconds(long started) =>
        (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;

    [LoggerMessage(Level = LogLevel.Debug, Message = "Habit setup suggestion stage {StageCode} outcome {OutcomeCode} suggestion {SuggestionMs} latency {LatencyMs}")]
    private static partial void LogTiming(ILogger logger, string stageCode, string outcomeCode, long suggestionMs, long latencyMs);
}
