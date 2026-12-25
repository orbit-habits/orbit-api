using MediatR;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Orbit.Application.Common;
using Orbit.Application.Goals.Services;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.ValueObjects;

namespace Orbit.Application.Habits.Commands;

public record BulkCreateHabitsCommand(
    Guid UserId,
    IReadOnlyList<BulkHabitItem> Habits,
    bool FromSyncReview = false,
    bool RequireAll = false) : IRequest<Result<BulkCreateResult>>, IIdempotentCommand, IIdempotencyFingerprint
{
    public string IdempotencyFingerprint => $"{FromSyncReview}:{RequireAll}:{BulkItemsFingerprint.Of(Habits)}";
}

public record BulkHabitItem(
    string Title,
    string? Description,
    FrequencyUnit? FrequencyUnit,
    int? FrequencyQuantity,
    IReadOnlyList<DayOfWeek>? Days = null,
    bool IsBadHabit = false,
    DateOnly? DueDate = null,
    TimeOnly? DueTime = null,
    TimeOnly? DueEndTime = null,
    bool ReminderEnabled = false,
    IReadOnlyList<int>? ReminderTimes = null,
    IReadOnlyList<BulkHabitItem>? SubHabits = null,
    bool IsGeneral = false,
    DateOnly? EndDate = null,
    bool IsFlexible = false,
    IReadOnlyList<ScheduledReminderTime>? ScheduledReminders = null,
    IReadOnlyList<ChecklistItem>? ChecklistItems = null,
    string? GoogleEventId = null,
    string? Emoji = null,
    IReadOnlyList<string>? Tags = null,
    int? IntervalWeeks = null,
    IReadOnlyList<RelativeReminderTime>? RelativeReminders = null,
    bool SlipAlertEnabled = false,
    DateOnly? StartDate = null,
    RepeatReminderOptions? RepeatReminder = null,
    IReadOnlyList<int>? MonthDays = null,
    IReadOnlyList<Guid>? TagIds = null,
    IReadOnlyList<Guid>? GoalIds = null,
    Guid? ParentHabitId = null,
    string? Placement = null)
{
    internal bool InheritParentFrequency { get; init; } = true;

    /// <summary>
    /// True for a top-level habit of a chat tool call that links habits or creates one habit. It follows the single create
    /// command: it lands on the first of its weekdays, and a start date in the past moves to the next due date. An item
    /// that arrives by the HTTP bulk endpoint keeps the plain bulk schedule.
    /// </summary>
    internal bool SingleCreateSchedule { get; init; }

    /// <summary>False for a dated child of an AI call: it keeps the cadence of its parent but not the weekdays.</summary>
    internal bool InheritParentDays { get; init; } = true;

    /// <summary>
    /// True for a child that says nothing about the bad-habit mark, so it takes the mark of a parent made with it. The
    /// fingerprint holds it only when true, so a call with an explicit mark keeps the fingerprint of the previous release.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool InheritParentBadHabit { get; init; }
}

public record BulkCreateResult(IReadOnlyList<BulkCreateItemResult> Results)
{
    [JsonPropertyName("applied_count")]
    public int AppliedCount => Results.Count(item => item.Status == BulkItemStatus.Success);

    [JsonPropertyName("total_matched")]
    public int TotalMatched => Results.Count;

    [JsonPropertyName("skipped_count")]
    public int SkippedCount => TotalMatched - AppliedCount;

    [JsonPropertyName("partial")]
    public bool Partial => AppliedCount != TotalMatched;
}

public record BulkCreateItemResult(
    int Index,
    BulkItemStatus Status,
    Guid? HabitId = null,
    string? Title = null,
    string? Error = null,
    string? Field = null,
    string? ErrorCode = null)
{
    /// <summary>The ids of the habits that the item created, in the order of its tree (the item first, then each sub-habit depth first). Never written to a client.</summary>
    [JsonIgnore]
    public IReadOnlyList<Guid> NodeIds { get; init; } = [];
}

public enum BulkItemStatus { Success, Failed }

/// <summary>Groups the repositories a bulk habit create touches to keep the handler constructor small.</summary>
public record BulkCreateHabitsRepositories(
    IGenericRepository<Habit> Habits,
    IGenericRepository<GoogleCalendarSyncSuggestion> Suggestions,
    IGenericRepository<Tag> Tags,
    IGenericRepository<Goal> Goals);

public partial class BulkCreateHabitsCommandHandler(
    BulkCreateHabitsRepositories repos,
    IPayGateService payGate,
    IUserDateService userDateService,
    IUnitOfWork unitOfWork,
    IMemoryCache cache,
    IAppConfigService appConfigService,
    IGoalCompletionService goalCompletionService,
    IGamificationService gamificationService,
    ILogger<BulkCreateHabitsCommandHandler> logger) : IRequestHandler<BulkCreateHabitsCommand, Result<BulkCreateResult>>
{
    public async Task<Result<BulkCreateResult>> Handle(BulkCreateHabitsCommand request, CancellationToken cancellationToken)
    {
        var limits = BulkHabitSubtree.CheckLimits(request.Habits);
        if (limits.IsFailure)
            return limits.PropagateError<BulkCreateResult>();
        var userToday = await userDateService.GetUserTodayAsync(request.UserId, cancellationToken);
        var result = await HabitCeilingLock.ExecuteAsync(
            unitOfWork,
            request.UserId,
            ct => HandleLockedAsync(request, userToday, ct),
            cancellationToken);

        if (result.IsSuccess)
            await CacheInvalidationHelper.InvalidateUserAiCachesAsync(cache, request.UserId, userToday);

        return result;
    }

    private async Task<Result<BulkCreateResult>> HandleLockedAsync(
        BulkCreateHabitsCommand request,
        DateOnly userToday,
        CancellationToken cancellationToken)
    {
        var newRootCount = request.Habits.Count(BulkHabitAnchors.CreatesRoot);
        if (newRootCount > 0)
        {
            var habitGate = await payGate.CanCreateHabits(request.UserId, newRootCount, cancellationToken);
            if (habitGate.IsFailure)
                return habitGate.PropagateError<BulkCreateResult>();
        }

        var maxDepth = await appConfigService.GetAsync(
            AppConfigKeys.MaxHabitDepth, AppConstants.MaxHabitDepth, cancellationToken);
        var maxTags = await appConfigService.GetAsync(
            AppConfigKeys.MaxTagsPerHabit, AppConstants.MaxTagsPerHabit, cancellationToken);

        var rootPositionCursor = await HabitBranch.NextPositionAsync(repos.Habits, request.UserId, null, cancellationToken);

        var weekStartDay = request.Habits.Any(item => item.StartDate.HasValue)
            ? await userDateService.GetUserWeekStartDayAsync(request.UserId, cancellationToken) : 1;
        var anchors = await BulkHabitAnchors.LoadAsync(
            repos.Habits, request.UserId, request.Habits, tracked: true, cancellationToken);
        var plans = new List<(Result<IReadOnlyList<BulkHabitSubtree.Node>> Subtree, string? Field)>();
        for (int i = 0; i < request.Habits.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var subtree = anchors.Plan(request.UserId, request.Habits[i], userToday, rootPositionCursor + i, maxDepth,
                cancellationToken, out var field, weekStartDay);
            plans.Add((subtree, field));
        }

        var links = await BulkHabitLinks.LoadAsync(repos, request.UserId,
            plans.Where(plan => plan.Subtree.IsSuccess).SelectMany(plan => plan.Subtree.Value).ToList(),
            cancellationToken);
        var results = new List<BulkCreateItemResult>();
        var planned = new List<IReadOnlyList<BulkHabitSubtree.Node>>();
        for (int i = 0; i < plans.Count; i++)
        {
            var item = request.Habits[i];
            var (subtree, field) = plans[i];
            string? linkField = null;
            var linked = subtree.IsSuccess ? links.Check(subtree.Value, maxTags, out linkField) : Result.Success();
            if (subtree.IsFailure || linked.IsFailure)
            {
                var failure = subtree.IsFailure ? subtree.PropagateError() : linked;
                results.Add(new(i, BulkItemStatus.Failed, Title: item.Title, Error: failure.Error,
                    Field: subtree.IsFailure ? field : linkField, ErrorCode: failure.ErrorCode));
                continue;
            }

            planned.Add(subtree.Value);
            results.Add(new(i, BulkItemStatus.Success, subtree.Value.Count > 0 ? subtree.Value[0].Habit.Id : item.ParentHabitId, item.Title)
            {
                NodeIds = subtree.Value.Select(node => node.Habit.Id).ToList()
            });
        }

        if (request.RequireAll && results.FirstOrDefault(result => result.Status == BulkItemStatus.Failed) is { } refused)
            return Result.Failure<BulkCreateResult>(refused.Error!, refused.ErrorCode);

        var featureGate = await CheckCreationGatesAsync(planned, cancellationToken);
        if (featureGate.IsFailure)
            return featureGate.PropagateError<BulkCreateResult>();

        var createdHabits = new List<Habit>();
        foreach (var node in planned.SelectMany(nodes => nodes))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await links.AttachAsync(node, repos.Tags, cancellationToken);
            await repos.Habits.AddAsync(node.Habit, cancellationToken);
            createdHabits.Add(node.Habit);
        }

        cancellationToken.ThrowIfCancellationRequested();
        anchors.ApplyChecklistAppends();
        if (request.FromSyncReview)
            await MarkSyncSuggestionsImported(request.UserId, createdHabits, cancellationToken);
        if (links.GoalIds.Count > 0)
            await goalCompletionService.SyncDerivedGoalsAsync(request.UserId, links.GoalIds, userToday,
                cancellationToken: cancellationToken);
        else
            await unitOfWork.SaveChangesAsync(cancellationToken);

        if (createdHabits.Count > 0)
            await ProcessCreationEffectsAsync(request.UserId, createdHabits.Count(habit => habit.ParentHabitId is null), cancellationToken);

        return Result.Success(new BulkCreateResult(results));
    }

    private async Task<Result> CheckCreationGatesAsync(
        IEnumerable<IReadOnlyList<BulkHabitSubtree.Node>> planned, CancellationToken ct)
    {
        foreach (var node in planned.SelectMany(nodes => nodes))
        {
            var gate = await HabitCreationGates.CheckAsync(node.Habit, payGate, ct);
            if (gate.IsFailure)
                return gate;
        }
        return Result.Success();
    }

    internal static async Task<Result> CheckArgumentsAsync(
        BulkCreateHabitsCommand request, BulkCreateHabitsRepositories repos, IUserDateService dates,
        IAppConfigService config, CancellationToken ct)
    {
        var limits = BulkHabitSubtree.CheckLimits(request.Habits);
        if (limits.IsFailure)
            return limits;
        var today = await dates.GetUserTodayAsync(request.UserId, ct);
        var maxDepth = await config.GetAsync(AppConfigKeys.MaxHabitDepth, AppConstants.MaxHabitDepth, ct);
        var maxTags = await config.GetAsync(AppConfigKeys.MaxTagsPerHabit, AppConstants.MaxTagsPerHabit, ct);
        var weekStartDay = request.Habits.Any(item => item.StartDate.HasValue)
            ? await dates.GetUserWeekStartDayAsync(request.UserId, ct) : 1;
        var anchors = await BulkHabitAnchors.LoadAsync(repos.Habits, request.UserId, request.Habits, false, ct);
        var planned = new List<IReadOnlyList<BulkHabitSubtree.Node>>();
        foreach (var item in request.Habits)
        {
            var subtree = anchors.Plan(request.UserId, item, today, 0, maxDepth, ct, out _, weekStartDay);
            if (subtree.IsFailure)
                return subtree;
            planned.Add(subtree.Value);
        }
        var links = await BulkHabitLinks.LoadAsync(
            repos, request.UserId, planned.SelectMany(nodes => nodes).ToList(), ct, tracked: false);
        return planned.Select(nodes => links.Check(nodes, maxTags, out _)).FirstOrDefault(check => check.IsFailure)
            ?? Result.Success();
    }

    private async Task ProcessCreationEffectsAsync(Guid userId, int createdRoots, CancellationToken cancellationToken)
    {
        await BestEffortEffect.RunAsync(unitOfWork,
            ct => gamificationService.ProcessHabitCreated(userId, ct, createdRoots),
            exception => LogEffectFailed(logger, exception, userId), cancellationToken);
        await BestEffortEffect.RunAsync(unitOfWork,
            ct => gamificationService.ProcessOnboardingChecklistAsync(userId, OnboardingChecklistSignal.HabitCreated, ct),
            exception => LogEffectFailed(logger, exception, userId), cancellationToken);
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "Habit creation effects failed for user {UserId}")]
    private static partial void LogEffectFailed(ILogger logger, Exception ex, Guid userId);

    private async Task MarkSyncSuggestionsImported(
        Guid userId,
        IReadOnlyList<Habit> createdHabits,
        CancellationToken cancellationToken)
    {
        var habitsByEventId = createdHabits
            .Where(h => h.UserId == userId && h.GoogleEventId is not null)
            .ToDictionary(h => h.GoogleEventId!, h => h.Id);

        if (habitsByEventId.Count == 0)
            return;

        var eventIds = habitsByEventId.Keys.ToList();
        var suggestions = await repos.Suggestions.FindTrackedAsync(
            s => s.UserId == userId && eventIds.Contains(s.GoogleEventId) && s.ImportedAtUtc == null,
            cancellationToken);

        var now = DateTime.UtcNow;
        foreach (var suggestion in suggestions)
        {
            if (habitsByEventId.TryGetValue(suggestion.GoogleEventId, out var habitId))
                suggestion.MarkImported(habitId, now);
        }
    }
}
