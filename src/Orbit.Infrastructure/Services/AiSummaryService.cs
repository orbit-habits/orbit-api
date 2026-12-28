using System.Text.Json;
using Microsoft.Extensions.Logging;
using Orbit.Application.Common;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.AI;

namespace Orbit.Infrastructure.Services;

public sealed partial class AiSummaryService(
    BudgetedAiCompletionClient aiClient,
    ILogger<AiSummaryService> logger) : ISummaryService
{
    internal const string SystemPrompt = TodayLine.Voice + "\n" + """
        The facts say how the day stands now. The open things are the items of pendingSteps, and the standalone tasks that are pending or in progress. nextStep is the one that comes first by its date and time.
        - While something is open, say what to do today, and never what is far away or can wait.
        - When nothing is open, close the day calmly in one sentence and suggest no thing to do. When every thing was skipped or none was planned, never say that the day was completed.
        - A skipped item is neither done nor open. For a bad habit, clean is a win, and slipped is never something to praise.
        - The sentence must hold for the whole part of the day in partOfDay. Never write "right now".
        Write in the profileLanguage supplied in the fact sheet, also when the titles are in another language.
        Return only a JSON object with "summary", the sentence, and "stepIds", the id of each open thing that the sentence talks about. For a routine, give the id of one of its open steps. Give an empty array when nothing is open.
        """;

    public async Task<Result<DailySummaryContent>> GenerateSummaryAsync(
        IEnumerable<Habit> allHabits,
        DailySummaryContext context,
        CancellationToken cancellationToken = default)
    {
        var nextStep = SelectNextStep(context);
        var scheduledHabits = SelectScheduledHabits(
            allHabits,
            context.UserToday,
            context.DateFrom,
            context.DateTo,
            context.WeekStartDay,
            context.ResolvedDueDateHabitIds);

        var prompt = BuildSummaryPrompt(scheduledHabits, context);

        if (logger.IsEnabled(LogLevel.Debug))
            LogGeneratingDailySummary(logger, context.DateFrom, context.Language);

        var names = scheduledHabits.Select(h => h.Title)
            .Concat(context.PendingHabits?.SelectMany(item => new[] { item.Title, item.ParentTitle ?? string.Empty }) ?? [])
            .ToArray();
        var open = context.PendingHabits?.Where(item => !item.HasPendingChildren).ToList();
        var times = open?.Select(item => item.DueTime).OfType<TimeOnly>().Select(TodayLine.TimeForms).ToList() ?? [];
        try
        {
            var line = await TodayLine.WriteAsync(async feedback =>
            {
                try
                {
                    return Read(await aiClient.CompleteJsonAsync<DailySummaryJson>(SystemPrompt, prompt + feedback,
                        temperature: 0.3, cancellationToken: cancellationToken, maxOutputTokens: 600, purpose: "daily_summary",
                        userId: context.UserId), names, times, open?.Select(item => item.Id).ToHashSet());
                }
                catch (JsonException) { return null; }
            }, problem => LogDailySummaryRefused(logger, problem));
            if (line is not null)
            {
                if (logger.IsEnabled(LogLevel.Debug))
                    LogDailySummaryGenerated(logger, line.Text.Length);
                return Result.Success(new DailySummaryContent(line.Text, string.Empty, line.Named));
            }
            LogInvalidDailySummary(logger);
        }
        catch (Exception exception) when (AiProviderErrors.IsQuotaExhausted(exception))
        {
            return Result.Failure<DailySummaryContent>(ErrorMessages.AiProviderQuotaExhausted);
        }
        catch (AiBudgetExceededException)
        {
            return Result.Failure<DailySummaryContent>(AiBudgetExceededException.Error);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogDailySummaryFailed(logger, ex);
        }
        return Result.Failure<DailySummaryContent>(ErrorMessages.AiSummaryUnavailable);
    }

    /// <summary>Only today knows its open things. A summary of another day names none of them by id.</summary>
    private static TodayLineDraft<IReadOnlyList<Guid>>? Read(DailySummaryJson? answer, IReadOnlyCollection<string> names,
        IReadOnlyList<string> times, HashSet<Guid>? open)
    {
        if (string.IsNullOrWhiteSpace(answer?.Summary)) return null;
        var text = AiPlainText.Normalize(answer.Summary, names);
        var steps = open is null ? [] : (answer.StepIds ?? []).Distinct().ToList();
        return open is null || steps.TrueForAll(open.Contains) && (steps.Count > 0 || open.Count == 0)
            ? new(text, steps, TodayLine.Problem(text, names, times))
            : new(text, [], "its stepIds are not the ids of open things");
    }

    private sealed record DailySummaryJson(string? Summary, Guid[]? StepIds = null);

    private static DailySummaryPendingHabit? SelectNextStep(DailySummaryContext context) =>
        DailySummaryPendingProjection.SelectNextStep(context.PendingHabits);

    private static List<Habit> SelectScheduledHabits(
        IEnumerable<Habit> allHabits,
        DateOnly userToday,
        DateOnly dateFrom,
        DateOnly dateTo,
        int weekStartDay,
        IReadOnlySet<Guid>? resolvedDueDateHabitIds)
    {
        var habitList = allHabits.ToList();

        var scheduledTopLevel = habitList
            .Where(h => h.ParentHabitId is null
                          && IsRelevant(
                              h,
                              dateFrom,
                              dateTo,
                              userToday,
                              weekStartDay,
                              resolvedDueDateHabitIds))
            .ToList();

        var selected = scheduledTopLevel.ToList();
        var parentIds = selected.Select(habit => habit.Id).ToHashSet();
        while (parentIds.Count > 0)
        {
            var children = habitList.Where(habit => habit.ParentHabitId.HasValue
                && parentIds.Contains(habit.ParentHabitId.Value)
                && IsRelevant(habit, dateFrom, dateTo, userToday, weekStartDay, resolvedDueDateHabitIds)).ToList();
            selected.AddRange(children);
            parentIds = children.Select(habit => habit.Id).ToHashSet();
        }
        return selected;
    }

    private static bool HasSkipLogInRange(Habit habit, DateOnly dateFrom, DateOnly dateTo) =>
        habit.Logs.Any(l => !l.IsDeleted && l.Date >= dateFrom && l.Date <= dateTo && l.Value == 0);

    private static bool IsDoneInRange(Habit habit, DateOnly dateFrom, DateOnly dateTo) =>
        HabitScheduleService.HasCompletedLogInRange(habit, dateFrom, dateTo);

    private static bool IsRelevant(
        Habit habit,
        DateOnly dateFrom,
        DateOnly dateTo,
        DateOnly userToday,
        int weekStartDay,
        IReadOnlySet<Guid>? resolvedDueDateHabitIds) =>
        IsDoneInRange(habit, dateFrom, dateTo)
        || HasSkipLogInRange(habit, dateFrom, dateTo)
        || (!habit.IsCompleted
            && (HabitScheduleService.GetScheduledDates(habit, dateFrom, dateTo, weekStartDay)
                .Any(date => habit.Schedule != HabitSchedule.Flexible || HabitScheduleService.IsFlexibleHabitDueOnDate(habit, date, habit.Logs, weekStartDay))
                || HabitScheduleService.IsOverdueOnDate(
                    habit,
                    userToday,
                    weekStartDay,
                    resolvedDueDateHabitIds?.Contains(habit.Id) == true)));

    private static DayPeriod ResolveDayPeriod(TimeOnly time)
    {
        var hour = time.Hour;
        if (hour < 11) return DayPeriod.Morning;
        if (hour < 17) return DayPeriod.Afternoon;
        if (hour < 21) return DayPeriod.Evening;
        return DayPeriod.Night;
    }

    private enum DayPeriod
    {
        Morning,
        Afternoon,
        Evening,
        Night
    }

    internal static string StripMarkdownFences(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.StartsWith("```"))
        {
            var lines = trimmed.Split('\n');
            if (lines.Length >= 2)
                trimmed = string.Join('\n', lines.Skip(1).Take(lines.Length - (lines[^1].TrimStart().StartsWith("```") ? 2 : 1)));
        }
        return trimmed.Trim();
    }

    internal static string CapToSentence(string text, int maxChars)
    {
        if (text.Length <= maxChars)
            return text;

        for (var i = maxChars - 1; i >= 0; i--)
        {
            if (text[i] is '.' or '!' or '?')
                return text[..(i + 1)];
        }

        for (var i = maxChars; i >= 0; i--)
        {
            if (char.IsWhiteSpace(text[i]))
                return text[..i].TrimEnd();
        }

        return text[..maxChars].TrimEnd();
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Debug, Message = "Generating daily summary (date: {Date}, language: {Language})...")]
    private static partial void LogGeneratingDailySummary(ILogger logger, DateOnly date, string language);

    [LoggerMessage(EventId = 2, Level = LogLevel.Debug, Message = "Daily summary generated successfully ({Length} chars)")]
    private static partial void LogDailySummaryGenerated(ILogger logger, int length);

    [LoggerMessage(EventId = 5, Level = LogLevel.Information, Message = "Daily summary refused because {Reason}")]
    private static partial void LogDailySummaryRefused(ILogger logger, string reason);

    [LoggerMessage(EventId = 4, Level = LogLevel.Warning, Message = "AI returned an unusable daily summary")]
    private static partial void LogInvalidDailySummary(ILogger logger);

    [LoggerMessage(EventId = 3, Level = LogLevel.Error, Message = "AI API call failed for daily summary")]
    private static partial void LogDailySummaryFailed(ILogger logger, Exception ex);

}
