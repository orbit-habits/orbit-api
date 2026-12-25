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
        HabitSetupSuggestion? paidSchedule = null;

        if (HabitSetupSuggestionCache.TryGet(cache, request.UserId, request.Title, language, out var cached)
            || (scheduleOnly && HabitSetupSuggestionCache.TryGetSchedule(
                cache, request.UserId, request.Title, language, out cached)))
        {
            LogTiming(logger, stage, "cache", 0, ElapsedMilliseconds(started), null, null, null);
            return Result.Success(cached);
        }

        var detailsOnly = request.Stage == HabitSetupStages.Details
            && HabitSetupSuggestionCache.TryGetPaidSchedule(
                cache, request.UserId, request.Title, language, out paidSchedule);

        if (!detailsOnly)
        {
            var reservation = await payGate.TryConsumeAiMessage(
                request.UserId,
                unitOfWork,
                cancellationToken);
            if (reservation.IsFailure)
                return reservation.PropagateError<HabitSetupSuggestion>();
        }

        var modelTiming = ModelStreamTiming.Begin();
        var suggestionStarted = Stopwatch.GetTimestamp();
        var suggestionResult = await CallModel(request.Title, language, scheduleOnly, detailsOnly, paidSchedule, cancellationToken);
        var suggestionMs = ElapsedMilliseconds(suggestionStarted);
        if (suggestionResult.IsFailure)
        {
            if (!detailsOnly)
                await payGate.RefundLastAiMessage(request.UserId, unitOfWork, CancellationToken.None);
            LogTiming(logger, stage, "failed", suggestionMs, ElapsedMilliseconds(started), null, null, null);
            return suggestionResult;
        }

        if (scheduleOnly)
        {
            HabitSetupSuggestionCache.SetSchedule(
                cache, request.UserId, request.Title, language, suggestionResult.Value, isPaid: true);
        }
        else
        {
            HabitSetupSuggestionCache.Set(cache, request.UserId, request.Title, language, suggestionResult.Value);
            if (detailsOnly)
                HabitSetupSuggestionCache.RemoveSchedule(cache, request.UserId, request.Title, language);
        }

        LogTiming(logger, stage, "ai", suggestionMs, ElapsedMilliseconds(started),
            modelTiming.FirstTokenMs, modelTiming.AnswerCompleteMs, modelTiming.TotalMs);

        return suggestionResult;
    }

    private async Task<Result<HabitSetupSuggestion>> CallModel(
        string title,
        string language,
        bool scheduleOnly,
        bool detailsOnly,
        HabitSetupSuggestion? paidSchedule,
        CancellationToken cancellationToken)
    {
        if (scheduleOnly)
            return await suggestionService.SuggestScheduleAsync(title, language, cancellationToken);

        if (!detailsOnly)
            return await suggestionService.SuggestSetupAsync(title, language, cancellationToken);

        var details = await suggestionService.SuggestDetailsAsync(title, language, cancellationToken);
        return details.IsFailure
            ? details
            : Result.Success(HabitSetupSuggestion.Merge(paidSchedule!, details.Value));
    }

    private static long ElapsedMilliseconds(long started) =>
        (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;

    [LoggerMessage(Level = LogLevel.Debug, Message = "Habit setup suggestion stage {StageCode} outcome {OutcomeCode} suggestion {SuggestionMs} latency {LatencyMs} first token {FirstTokenMs} schedule {ScheduleMs} model {ModelMs}")]
    private static partial void LogTiming(ILogger logger, string stageCode, string outcomeCode, long suggestionMs, long latencyMs,
        long? firstTokenMs, long? scheduleMs, long? modelMs);
}
