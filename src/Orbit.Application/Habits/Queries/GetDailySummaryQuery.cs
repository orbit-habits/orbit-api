using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Orbit.Application.Common;
using Orbit.Application.Gamification.Commands;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Habits.Queries;

/// <summary>
/// The daily-summary payload returned to clients. <paramref name="Insight"/> is retained on the
/// contract only for legacy mobile clients (pre-July-2026 builds) that still parse and render a
/// nudge chip; it is always mapped empty regardless of cache contents and is no longer generated.
/// </summary>
public record DailySummaryResponse(string Summary, string Insight, bool FromCache,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] Orbit.Application.Chat.DaySummaryCard? ReadCard = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? SourceRevision = null);

public record GetDailySummaryQuery(
    Guid UserId,
    DateOnly DateFrom,
    DateOnly DateTo,
    string Language, bool GenerateNarrative = true,
    bool ReconcileAchievements = true) : IRequest<Result<DailySummaryResponse>>;

public record HabitSummarySlipDate(Guid HabitId, DateOnly Date);

public class GetDailySummaryQueryHandler(
    IGenericRepository<Habit> habitRepository,
    IGenericRepository<User> userRepository,
    IGenericRepository<HabitLog> habitLogRepository,
    IHabitSummaryLogReader summaryLogReader,
    IPayGateService payGate,
    ISummaryService summaryService,
    IMemoryCache cache,
    IUserDateService userDateService,
    IMediator mediator) : IRequestHandler<GetDailySummaryQuery, Result<DailySummaryResponse>>
{
    public async Task<Result<DailySummaryResponse>> Handle(
        GetDailySummaryQuery request,
        CancellationToken cancellationToken)
    {
        var gateCheck = await payGate.CanUseDailySummary(request.UserId, cancellationToken);
        if (gateCheck.IsFailure)
            return gateCheck.PropagateError<DailySummaryResponse>();

        var user = await userRepository.GetByIdAsync(request.UserId, cancellationToken);
        if (user is null)
            return Result.Failure<DailySummaryResponse>(ErrorMessages.UserNotFound);

        var effectiveLanguage = LocaleHelper.EffectiveLanguage(user.Language, request.Language);

        var nowAtUtc = DateTime.UtcNow;
        var userTimeZone = TimeZoneHelper.FindTimeZone(user.TimeZone);
        var userNow = TimeZoneInfo.ConvertTimeFromUtc(nowAtUtc, userTimeZone);
        var userToday = await userDateService.GetUserTodayAsync(request.UserId, cancellationToken);
        var currentLocalTime = request.DateFrom == userToday && request.DateTo == request.DateFrom
            ? TimeOnly.FromDateTime(userNow)
            : (TimeOnly?)null;
        var cacheScopeKey = CacheKey(request.UserId, request.DateFrom, effectiveLanguage, SummaryTimeBucket(currentLocalTime));
        var stamp = await ReadStampAsync(request, user, userToday, cancellationToken);
        if (ReadSnapshot(request, cacheScopeKey, stamp) is { } unchanged)
            return Result.Success(unchanged);

        if (request.ReconcileAchievements)
            await mediator.Send(new GrantCleanDayAchievementCommand(request.UserId), cancellationToken);

        if (request.GenerateNarrative && !user.AiSummaryEnabled)
            return Result.Failure<DailySummaryResponse>(ErrorMessages.AiSummaryDisabled);

        var habits = await habitRepository.FindAsync(
            h => h.UserId == request.UserId && h.Schedule != HabitSchedule.General,
            q => q.Include(h => h.Goals), cancellationToken);
        var schedule = await mediator.Send(new GetDailySummaryScheduleQuery(request.UserId,
            request.DateFrom, request.DateTo, habits), cancellationToken);
        if (schedule.IsFailure) return schedule.PropagateError<DailySummaryResponse>();
        var scheduleItems = schedule.Value.Items;

        if (!request.GenerateNarrative && request.DateFrom == request.DateTo)
        {
            var (dayCard, dayRevision) = DailySummaryReadProjection.Project([], request.DateFrom,
                request.DateTo, userTimeZone, user.WeekStartDay, user.CurrentStreak, scheduleItems, userToday);
            return Result.Success(new DailySummaryResponse(string.Empty, string.Empty, false, dayCard, dayRevision));
        }

        var pendingHabits = PendingHabitsForToday(request, scheduleItems, userToday);

        var windows = BuildLogWindows(habits, request.DateFrom, request.DateTo, userToday, user.WeekStartDay);
        var logFacts = await summaryLogReader.ReadAsync(windows, cancellationToken);
        var logsByHabit = logFacts
            .GroupBy(log => log.HabitId)
            .ToDictionary(group => group.Key, group => group
                .Select(log => HabitLog.FromSummaryRead(log.HabitId, log.Date, log.Value)).ToList());
        foreach (var habit in habits)
            habit.LoadScheduleLogsForRead(logsByHabit.GetValueOrDefault(habit.Id) ?? []);

        var cacheKey = $"{cacheScopeKey}:{NarrativeFacts(request, pendingHabits, habits)}";
        var cached = ReadCachedSummary(request, cacheKey) is { } saved && NamesOnlyOpenSteps(saved.Content, pendingHabits) ? saved : null;
        var fromCache = cached is not null;

        var summaryHabits = habits.ToList();
        var dueDateResolution = summaryHabits
            .Where(habit => habit.Logs.Any(log => log.Date == habit.NextDueDate && log.Value >= 0))
            .Select(habit => habit.Id)
            .ToHashSet();

        var lastBadHabitSlipDates = await LoadLastBadHabitSlipDates(
            summaryHabits, userToday, cancellationToken);

        var (readCard, revision) = DailySummaryReadProjection.Project(summaryHabits,
            request.DateFrom, request.DateTo, userTimeZone, user.WeekStartDay, user.CurrentStreak, scheduleItems, userToday);
        if (fromCache)
            StoreSnapshot(request, cacheScopeKey, new SummarySnapshot(stamp, cacheKey, readCard, revision), SummaryExpiry(request.DateFrom, userTimeZone));
        if (!request.GenerateNarrative || fromCache)
            return Result.Success(new DailySummaryResponse(fromCache ? cached!.Content.Summary : string.Empty,
                string.Empty, fromCache, readCard, revision));

        var summaryResult = await summaryService.GenerateSummaryAsync(
            summaryHabits,
            new DailySummaryContext(
                request.DateFrom,
                request.DateTo,
                userToday,
                effectiveLanguage,
                currentLocalTime,
                user.CurrentStreak,
                user.StreakFreezesAccumulated,
                lastBadHabitSlipDates,
                user.WeekStartDay,
                dueDateResolution,
                UserId: request.UserId,
                PendingHabits: pendingHabits),
            cancellationToken);

        if (summaryResult.IsFailure)
            return summaryResult.PropagateError<DailySummaryResponse>();

        if (string.IsNullOrWhiteSpace(summaryResult.Value.Summary))
            return Result.Failure<DailySummaryResponse>(ErrorMessages.AiSummaryUnavailable);

        var expiry = SummaryExpiry(request.DateFrom, userTimeZone);
        StoreSummary(cacheScopeKey, cacheKey, new ScopedSummary(request.DateFrom, request.DateTo, summaryResult.Value),
            new MemoryCacheEntryOptions { AbsoluteExpiration = expiry });
        StoreSnapshot(request, cacheScopeKey, new SummarySnapshot(stamp, cacheKey, readCard, revision), expiry);

        return Result.Success(new DailySummaryResponse(
            summaryResult.Value.Summary, string.Empty, FromCache: false, readCard, revision));
    }

    /// <summary>
    /// The facts that the sentence can name: the next step, or how the day closed when no step is left.
    /// They come from the same objects as the model input, so a text never answers for facts that it was not written from.
    /// </summary>
    private static string NarrativeFacts(
        GetDailySummaryQuery request, IReadOnlyList<DailySummaryPendingHabit>? pendingHabits, IReadOnlyList<Habit> habits)
    {
        if (DailySummaryPendingProjection.SelectNextStep(pendingHabits) is { } nextStep)
            return $"{nextStep.Id:N}:{DailySummaryPendingProjection.OrderBasis(nextStep)}:{nextStep.Title}:{nextStep.ParentTitle}";

        var logs = habits.SelectMany(habit => habit.Logs
            .Where(log => log.Date >= request.DateFrom && log.Date <= request.DateTo)
            .Select(log => (habit.IsBadHabit, log.Value))).ToList();
        var done = logs.Exists(log => !log.IsBadHabit && log.Value > 0);
        var skipped = logs.Exists(log => log.Value == 0);
        var slipped = logs.Exists(log => log.IsBadHabit && log.Value > 0);
        return $"none:{done}:{skipped}:{slipped}";
    }

    /// <summary>The sentence can name more than the next step. It is old as soon as one of the things that it names is not open any more.</summary>
    private static bool NamesOnlyOpenSteps(DailySummaryContent content, IReadOnlyList<DailySummaryPendingHabit>? pendingHabits) =>
        content.NamedSteps is not { Count: > 0 } named || named.All(id => pendingHabits?.Any(item => item.Id == id) == true);

    private ScopedSummary? ReadCachedSummary(GetDailySummaryQuery request, string key)
    {
        cache.TryGetValue(key, out ScopedSummary? cached);
        return request.GenerateNarrative && cached is not null && !string.IsNullOrWhiteSpace(cached.Content.Summary)
            && cached.From == request.DateFrom && cached.To == request.DateTo ? cached : null;
    }

    private void StoreSummary(string scopeKey, string key, ScopedSummary summary, MemoryCacheEntryOptions options)
    {
        if (cache.TryGetValue(scopeKey, out object? previous) && previous is string previousKey && previousKey != key)
            cache.Remove(previousKey);
        cache.Set(scopeKey, key, options);
        cache.Set(key, summary, options);
    }

    private static DateTimeOffset SummaryExpiry(DateOnly date, TimeZoneInfo userTimeZone)
    {
        var localEndOfDay = DateTime.SpecifyKind(date.ToDateTime(TimeOnly.MaxValue), DateTimeKind.Unspecified);
        var endOfDay = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(localEndOfDay, userTimeZone), TimeSpan.Zero);
        return endOfDay > DateTimeOffset.UtcNow ? endOfDay : DateTimeOffset.UtcNow.AddMinutes(5);
    }

    /// <summary>
    /// Everything that the whole answer depends on besides the text. The version of the user moves with each change of a habit,
    /// log, goal or tag. It is null when the cache has no version, and then no answer is kept.
    /// </summary>
    private async Task<string?> ReadStampAsync(
        GetDailySummaryQuery request, User user, DateOnly userToday, CancellationToken cancellationToken)
    {
        if (!request.GenerateNarrative || !user.AiSummaryEnabled)
            return null;
        var version = await CacheInvalidationHelper.VersionSuffixAsync(cache, request.UserId, cancellationToken);
        return version.Length == 0 ? null : string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{version}:{request.DateTo:yyyy-MM-dd}:{userToday:yyyy-MM-dd}:{user.TimeZone}:{user.WeekStartDay}:{user.CurrentStreak}");
    }

    private DailySummaryResponse? ReadSnapshot(GetDailySummaryQuery request, string scopeKey, string? stamp)
    {
        if (stamp is null || !cache.TryGetValue(SnapshotKey(request, scopeKey), out SummarySnapshot? snapshot)
            || snapshot is null || snapshot.Stamp != stamp)
            return null;
        return ReadCachedSummary(request, snapshot.NarrativeKey) is { } cached
            ? new DailySummaryResponse(cached.Content.Summary, string.Empty, true, snapshot.Card, snapshot.Revision)
            : null;
    }

    private void StoreSnapshot(GetDailySummaryQuery request, string scopeKey, SummarySnapshot snapshot, DateTimeOffset expiry)
    {
        if (snapshot.Stamp is null) return;
        cache.Set(SnapshotKey(request, scopeKey), snapshot, new MemoryCacheEntryOptions
        {
            AbsoluteExpiration = expiry,
            SlidingExpiration = SnapshotIdleTime
        });
    }

    /// <summary>A read without the achievement step must not answer for one that still has to take it.</summary>
    private static string SnapshotKey(GetDailySummaryQuery request, string scopeKey) =>
        request.ReconcileAchievements ? $"{scopeKey}:answer" : $"{scopeKey}:answer-only";

    private static readonly TimeSpan SnapshotIdleTime = TimeSpan.FromHours(1);

    private sealed record SummarySnapshot(string? Stamp, string NarrativeKey, Orbit.Application.Chat.DaySummaryCard Card, string Revision);

    private sealed record ScopedSummary(DateOnly From, DateOnly To, DailySummaryContent Content);

    private static IReadOnlyList<DailySummaryPendingHabit>? PendingHabitsForToday(
        GetDailySummaryQuery request, IReadOnlyList<HabitScheduleItem> scheduleItems, DateOnly today) =>
        request.DateFrom == today && request.DateTo == today
            ? DailySummaryPendingProjection.Project(scheduleItems, today)
            : null;

    /// <summary>The day of a missed moved occurrence, whose log tells whether the habit is still overdue.</summary>
    private static IEnumerable<HabitSummaryLogWindow> MovedOccurrenceWindow(Habit habit, DateOnly userToday) =>
        !habit.IsBadHabit && habit.Schedule == HabitSchedule.Recurring && !habit.IsCompleted
            && habit.MovedOccurrenceDate is { } moved && moved < userToday
            ? [new HabitSummaryLogWindow(habit.Id, moved, moved)]
            : [];

    /// <summary>The days before a range that belong to the first turn of the range: the rate of the range reads that whole turn.</summary>
    private static IEnumerable<HabitSummaryLogWindow> OpeningTurnWindow(
        Habit habit, DateOnly dateFrom, DateOnly dateTo, int weekStartDay)
    {
        if (dateFrom == dateTo || habit.IsBadHabit || !HabitTurns.CountsByCalendarPeriod(habit))
            yield break;
        var turnStart = HabitTurns.StartOf(habit, dateFrom, weekStartDay);
        if (turnStart < dateFrom)
            yield return new HabitSummaryLogWindow(habit.Id, turnStart, dateFrom.AddDays(-1));
    }

    private static IReadOnlyList<HabitSummaryLogWindow> BuildLogWindows(
        IEnumerable<Habit> habits, DateOnly dateFrom, DateOnly dateTo, DateOnly userToday, int weekStartDay)
    {
        var result = new List<HabitSummaryLogWindow>();
        foreach (var habit in habits)
        {
            var windows = new List<HabitSummaryLogWindow>
            {
                new(habit.Id, dateFrom, dateTo)
            };
            var historyTo = dateTo < userToday ? dateTo : userToday;
            var historyFrom = historyTo.AddDays(-Math.Min(AppConstants.DailySummaryHistoryDays - 1, historyTo.DayNumber));
            windows.Add(new HabitSummaryLogWindow(habit.Id, historyFrom, historyTo));
            if (habit.Schedule == HabitSchedule.Flexible && habit.FrequencyUnit is not null)
            {
                windows.Add(new HabitSummaryLogWindow(habit.Id,
                    HabitScheduleService.GetWindowStart(habit, dateFrom, weekStartDay),
                    HabitScheduleService.GetWindowEnd(habit, dateTo, weekStartDay)));
            }
            windows.AddRange(OpeningTurnWindow(habit, dateFrom, dateTo, weekStartDay));
            windows.AddRange(MovedOccurrenceWindow(habit, userToday));
            if (!habit.IsBadHabit && habit.Schedule == HabitSchedule.Recurring && !habit.IsCompleted
                && habit.NextDueDate < userToday
                && !HabitScheduleService.IsHabitDueOnDate(habit, userToday, weekStartDay))
            {
                var latest = userToday.AddDays(-1);
                if (habit.EndDate.HasValue && habit.EndDate.Value < latest)
                    latest = habit.EndDate.Value;

                if (latest >= habit.NextDueDate)
                {
                    var earliest = latest.AddDays(-Math.Min(AppConstants.MaxReadRangeDays - 1, latest.DayNumber));
                    var from = habit.NextDueDate > earliest ? habit.NextDueDate : earliest;
                    windows.AddRange(HabitScheduleService.GetScheduledDates(habit, from, latest, weekStartDay)
                        .Select(date => new HabitSummaryLogWindow(habit.Id, date, date)));
                }

                if ((!habit.EndDate.HasValue || habit.NextDueDate <= habit.EndDate.Value)
                    && HabitScheduleService.IsHabitDueOnDate(habit, habit.NextDueDate, weekStartDay))
                    windows.Add(new HabitSummaryLogWindow(habit.Id, habit.NextDueDate, habit.NextDueDate));
            }

            foreach (var window in windows.OrderBy(window => window.From))
            {
                if (result.Count > 0 && result[^1].HabitId == habit.Id
                    && window.From.DayNumber <= result[^1].To.DayNumber + 1)
                {
                    var previous = result[^1];
                    result[^1] = previous with { To = window.To > previous.To ? window.To : previous.To };
                }
                else
                {
                    result.Add(window);
                }
            }
        }

        return result;
    }

    private async Task<IReadOnlyDictionary<Guid, DateOnly>> LoadLastBadHabitSlipDates(
        IReadOnlyList<Habit> habits, DateOnly userToday, CancellationToken cancellationToken)
    {
        var badHabitIds = habits.Where(h => h.IsBadHabit).Select(h => h.Id).ToHashSet();
        if (badHabitIds.Count == 0)
            return new Dictionary<Guid, DateOnly>();

        var slipDates = await habitLogRepository.ProjectAsync(
            log => badHabitIds.Contains(log.HabitId) && log.Value > 0 && log.Date <= userToday,
            query => query.Where(log => !query.Any(later => later.HabitId == log.HabitId && later.Date > log.Date))
                .Select(log => new HabitSummarySlipDate(log.HabitId, log.Date)).Distinct(), cancellationToken);
        return slipDates.ToDictionary(row => row.HabitId, row => row.Date);
    }

    private static string SummaryTimeBucket(TimeOnly? currentLocalTime)
    {
        if (!currentLocalTime.HasValue) return "timeless";

        var hour = currentLocalTime.Value.Hour;
        if (hour < 11) return "morning";
        if (hour < 17) return "afternoon";
        if (hour < 21) return "evening";
        return "night";
    }

    private static string CacheKey(Guid userId, DateOnly date, string language, string timeBucket) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"summary:{userId}:{date:yyyy-MM-dd}:{language}:{timeBucket}");
}
