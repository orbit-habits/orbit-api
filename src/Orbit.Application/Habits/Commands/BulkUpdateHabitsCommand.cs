using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Application.Goals.Services;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.ValueObjects;

namespace Orbit.Application.Habits.Commands;

public sealed record BulkHabitChanges(
    bool HasTitle = false,
    string? Title = null,
    bool HasDescription = false,
    string? Description = null,
    bool HasEmoji = false,
    string? Emoji = null,
    bool HasFrequencyUnit = false,
    FrequencyUnit? FrequencyUnit = null,
    bool HasFrequencyQuantity = false,
    int? FrequencyQuantity = null,
    bool HasIntervalWeeks = false,
    int? IntervalWeeks = null,
    bool HasDays = false,
    IReadOnlyList<DayOfWeek>? Days = null,
    bool HasDueDate = false,
    DateOnly? DueDate = null,
    bool HasEndDate = false,
    DateOnly? EndDate = null,
    bool HasDueTime = false,
    TimeOnly? DueTime = null,
    bool HasIsBadHabit = false,
    bool IsBadHabit = false,
    bool HasIsFlexible = false,
    bool IsFlexible = false,
    bool HasReminderEnabled = false,
    bool ReminderEnabled = false,
    bool HasReminderTimes = false,
    IReadOnlyList<int>? ReminderTimes = null,
    bool HasChecklistItems = false,
    IReadOnlyList<ChecklistItem>? ChecklistItems = null,
    bool HasScheduledReminders = false,
    IReadOnlyList<ScheduledReminderTime>? ScheduledReminders = null,
    bool HasDueEndTime = false,
    TimeOnly? DueEndTime = null,
    bool HasIsGeneral = false,
    bool IsGeneral = false,
    bool HasSlipAlertEnabled = false,
    bool SlipAlertEnabled = false,
    bool HasRelativeReminders = false,
    IReadOnlyList<RelativeReminderTime>? RelativeReminders = null,
    bool HasStartDate = false,
    DateOnly? StartDate = null,
    bool HasRepeatReminder = false,
    RepeatReminderOptions? RepeatReminder = null,
    bool HasMonthDays = false,
    IReadOnlyList<int>? MonthDays = null)
{
    public bool HasAnyChange =>
        HasTitle || HasDescription || HasEmoji || HasFrequencyUnit || HasFrequencyQuantity
        || HasIntervalWeeks || HasDays || HasDueDate || HasEndDate || HasDueTime
        || HasIsBadHabit || HasIsFlexible || HasReminderEnabled || HasReminderTimes
        || HasChecklistItems || HasScheduledReminders || HasDueEndTime || HasIsGeneral
        || HasSlipAlertEnabled || HasRelativeReminders || HasStartDate || HasRepeatReminder
        || HasMonthDays;
}

/// <summary>
/// One habit of a per-habit bulk update, with its own changes. <paramref name="TagIds"/> and <paramref name="GoalIds"/>
/// replace the links of the habit: null keeps them and an empty list clears them. <paramref name="ParentHabitId"/> moves the
/// habit under an existing parent and <paramref name="ClearParent"/> makes it a top-level habit. <paramref name="TagNames"/>
/// add the tags of that name to the tag set: an existing tag is reused and a missing one is created. The start date is
/// <see cref="BulkHabitChanges.StartDate"/>.
/// </summary>
public sealed record BulkHabitItemChanges(
    Guid HabitId,
    BulkHabitChanges Changes,
    IReadOnlyList<Guid>? TagIds = null,
    IReadOnlyList<Guid>? GoalIds = null,
    Guid? ParentHabitId = null,
    bool ClearParent = false,
    IReadOnlyList<string>? TagNames = null)
{
    public bool HasLinks => TagIds is not null || TagNames is not null || GoalIds is not null || ParentHabitId.HasValue || ClearParent;
    internal bool HasTagInput => TagIds is not null || TagNames is not null;

    public bool HasAnyChange => Changes.HasAnyChange || HasLinks;
}

public enum BulkHabitItemStatus { Success, NotFound, Invalid }

/// <summary>The result of one item of a per-habit bulk update. <paramref name="Index"/> is the position in the request.</summary>
public sealed record BulkHabitItemResult(
    int Index,
    Guid HabitId,
    BulkHabitItemStatus Status,
    string? Error = null,
    string? ErrorCode = null,
    string? Field = null);

/// <summary>
/// A bulk update. The filter form applies <paramref name="Changes"/> to every match. The per-habit form carries
/// <paramref name="Items"/>: one query by id, one save. <paramref name="RequireAll"/> refuses it, with no write, when any item fails.
/// </summary>
public sealed record BulkUpdateHabitsCommand(
    Guid UserId,
    BulkHabitFilter Filter,
    BulkHabitChanges Changes,
    IReadOnlyList<BulkHabitItemChanges>? Items = null,
    bool RequireAll = false) : IRequest<Result<BulkHabitMutationResult>>
{
    /// <summary>Set by the validator for one item, so an item that only links tags, goals or a parent is not an empty change.</summary>
    internal bool ForItem { get; init; }

    public static BulkUpdateHabitsCommand ForItems(Guid userId, IReadOnlyList<BulkHabitItemChanges> items,
        bool requireAll = false) =>
        new(userId, new BulkHabitFilter(false, items.Select(item => item.HabitId).ToList(), IncludeCompleted: true),
            new BulkHabitChanges(), items, requireAll);
}

/// <summary>
/// The counts of a bulk habit write. <paramref name="UnchangedCount"/> counts the matched habits that already had the
/// requested state, so they need no write. Such a habit is not a skipped item and does not make the result partial.
/// </summary>
public sealed record BulkHabitMutationResult(
    int AppliedCount,
    int TotalMatched,
    int SkippedCount,
    bool Partial,
    int UnchangedCount = 0,
    IReadOnlyList<BulkHabitItemResult>? Items = null);

public sealed partial class BulkUpdateHabitsCommandHandler(
    IGenericRepository<Habit> habitRepository,
    IUserDateService userDateService,
    IPayGateService payGate,
    IUnitOfWork unitOfWork,
    IMemoryCache cache,
    ILogger<BulkUpdateHabitsCommandHandler> logger,
    IGenericRepository<Tag> tagRepository,
    IGenericRepository<Goal> goalRepository,
    IGoalCompletionService goalCompletionService,
    IAppConfigService appConfigService,
    IGenericRepository<SentReminder> sentReminderRepository) : IRequestHandler<BulkUpdateHabitsCommand, Result<BulkHabitMutationResult>>
{
    internal const int ChunkSize = 100;

    public async Task<Result<BulkHabitMutationResult>> Handle(
        BulkUpdateHabitsCommand request,
        CancellationToken cancellationToken)
    {
        if (request.Items is not null)
            return await HandleItemsAsync(request, cancellationToken);

        var selectedHabits = await BulkHabitSelection.LoadAsync(
            habitRepository,
            request.UserId,
            request.Filter,
            cancellationToken,
            includeTags: false);
        var selectedIds = selectedHabits.Select(habit => habit.Id).ToList();
        var totalMatched = selectedIds.Count;
        var appliedCount = 0;
        var stopped = false;
        var today = await userDateService.GetUserTodayAsync(request.UserId, cancellationToken);

        foreach (var chunk in selectedIds.Chunk(ChunkSize))
        {
            Result<int> chunkResult;
            try
            {
                chunkResult = await HabitCeilingLock.ExecuteAsync(
                    unitOfWork,
                    request.UserId,
                    transactionToken => ApplyChunkAsync(
                        request.UserId,
                        chunk,
                        request.Changes,
                        today,
                        transactionToken),
                    cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                unitOfWork.DiscardChanges();
                LogChunkFailed(logger, appliedCount, totalMatched, ex);
                stopped = true;
                break;
            }

            if (chunkResult.IsFailure)
            {
                if (appliedCount == 0)
                    return chunkResult.PropagateError<BulkHabitMutationResult>();
                stopped = true;
                break;
            }

            appliedCount += chunkResult.Value;
        }

        if (appliedCount > 0)
            await CacheInvalidationHelper.InvalidateUserAiCachesAsync(cache, request.UserId, today);

        var skippedCount = totalMatched - appliedCount;
        return Result.Success(new BulkHabitMutationResult(
            appliedCount,
            totalMatched,
            skippedCount,
            stopped || skippedCount > 0));
    }

    internal static async Task<Result> CheckArgumentsAsync(BulkUpdateHabitsCommand request,
        IGenericRepository<Habit> repository, IUserDateService dates, BulkUpdateLinkPorts ports, CancellationToken ct)
    {
        if (request.Items is not null)
        {
            var plan = await PlanItemsAsync(request.UserId, request.Items, await dates.GetUserTodayAsync(request.UserId, ct),
                repository, dates, ports, forWrite: false, ct);
            return request.RequireAll && plan.Failed.Count > 0
                ? Result.Failure(plan.Failed[0].Error!, plan.Failed[0].ErrorCode)
                : Result.Success();
        }

        var habits = await BulkHabitSelection.LoadAsync(repository, request.UserId, request.Filter, ct);
        var ownership = OwnershipValidation.AllResolved(request.Filter.HabitIds, habits, h => h.Id, ErrorMessages.HabitNotFound);
        if (ownership.IsFailure)
            return ownership;
        if (habits.Count == 0)
            return Result.Failure("No matching habits found.");
        var today = await dates.GetUserTodayAsync(request.UserId, ct);
        var updates = habits.Select(habit => (Habit: habit, Update: HabitUpdateValidation.ResolveUpdate(habit, request.Changes, today))).ToList();
        var failed = updates.FirstOrDefault(item => item.Update.IsFailure).Update;
        if (failed is not null)
            return failed.PropagateError();
        return await ValidateUpdatesAsync(request.UserId, updates.Select(item => (item.Habit, item.Update.Value)).ToList(), repository, ct);
    }

    private sealed record PlannedItem(int Index, Habit Habit, HabitUpdateParams Update, BulkHabitItemChanges Item,
        Guid? FinalParentId);

    private sealed record ItemsPlan(IReadOnlyList<PlannedItem> Valid, IReadOnlyList<BulkHabitItemResult> Failed,
        BulkHabitUpdateLinks Links);

    private async Task<Result<BulkHabitMutationResult>> HandleItemsAsync(
        BulkUpdateHabitsCommand request,
        CancellationToken cancellationToken)
    {
        var items = request.Items!;
        var today = await userDateService.GetUserTodayAsync(request.UserId, cancellationToken);
        var results = new List<BulkHabitItemResult>();
        var applied = await HabitCeilingLock.ExecuteAsync(
            unitOfWork,
            request.UserId,
            async transactionToken =>
            {
                results.Clear();
                var plan = await PlanItemsAsync(request.UserId, items, today, habitRepository, userDateService,
                    new BulkUpdateLinkPorts(tagRepository, goalRepository, appConfigService), forWrite: true, transactionToken);
                results.AddRange(plan.Failed);
                if (request.RequireAll && plan.Failed.Count > 0)
                    return Result.Failure<int>(plan.Failed[0].Error!, plan.Failed[0].ErrorCode);
                var gated = await CheckGatesAsync(request.UserId,
                    plan.Valid.Select(item => (item.Habit, item.Update, item.FinalParentId)).ToList(), transactionToken);
                if (gated.IsFailure)
                    return gated.PropagateError<int>();
                var affectedGoalIds = new HashSet<Guid>();
                var resetReminderIds = new List<Guid>();
                foreach (var planned in plan.Valid)
                {
                    var setup = ReminderSetup.Of(planned.Habit);
                    ApplyItem(planned, plan.Links, affectedGoalIds);
                    if (setup.ChangedBy(planned.Habit))
                        resetReminderIds.Add(planned.Habit.Id);
                    results.Add(new BulkHabitItemResult(planned.Index, planned.Habit.Id, BulkHabitItemStatus.Success));
                }
                foreach (var tag in plan.Links.NewTags)
                    await tagRepository.AddAsync(tag, transactionToken);
                await SentReminderReset.ClearTodayAsync(sentReminderRepository, resetReminderIds, today, transactionToken);
                if (affectedGoalIds.Count > 0)
                    await goalCompletionService.SyncDerivedGoalsAsync(request.UserId, affectedGoalIds, today,
                        cancellationToken: transactionToken);
                else if (plan.Valid.Count > 0)
                    await unitOfWork.SaveChangesAsync(transactionToken);
                return Result.Success(plan.Valid.Count);
            },
            cancellationToken);
        if (applied.IsFailure)
            return applied.PropagateError<BulkHabitMutationResult>();

        if (applied.Value > 0)
            await CacheInvalidationHelper.InvalidateUserAiCachesAsync(cache, request.UserId, today);
        var skipped = items.Count - applied.Value;
        return Result.Success(new BulkHabitMutationResult(applied.Value, items.Count, skipped, skipped > 0,
            Items: results.OrderBy(result => result.Index).ToList()));
    }

    private static void ApplyItem(PlannedItem planned, BulkHabitUpdateLinks links, HashSet<Guid> affectedGoalIds)
    {
        var (_, habit, update, item, finalParentId) = planned;
        if (item.HasTagInput)
            habit.Update(update, links.Tags(item), links.MaxTags);
        else
            habit.Update(update);
        if ((item.ParentHabitId.HasValue || item.ClearParent) && habit.ParentHabitId != finalParentId)
            habit.SetParentHabitId(finalParentId);
        if (item.GoalIds is not null)
            affectedGoalIds.UnionWith(links.ReplaceGoals(habit, item.GoalIds));
    }

    /// <summary>
    /// One query by id loads every habit, the tags, goals and habit tree load once for the items that link them, then each
    /// item resolves in memory in request order. A check tracks no entity.
    /// </summary>
    private static async Task<ItemsPlan> PlanItemsAsync(Guid userId, IReadOnlyList<BulkHabitItemChanges> items,
        DateOnly today, IGenericRepository<Habit> repository, IUserDateService dates, BulkUpdateLinkPorts ports,
        bool forWrite, CancellationToken cancellationToken)
    {
        var ids = items.Select(item => item.HabitId).Distinct().ToArray();
        var withTags = items.Any(item => item.HasTagInput);
        var withGoals = items.Any(item => item.GoalIds is not null);
        Func<IQueryable<Habit>, IQueryable<Habit>> include = query =>
        {
            if (withTags)
                query = query.Include(habit => habit.Tags);
            if (withGoals)
                query = query.Include(habit => habit.Goals);
            return query;
        };
        var needsReload = forWrite
            && (repository is not ITrackedEntityLookup<Habit> tracked || tracked.HasTrackedEntities(ids));
        var habits = forWrite
            ? await repository.FindTrackedAsync(habit => habit.UserId == userId && ids.Contains(habit.Id),
                include, cancellationToken)
            : await repository.FindAsync(habit => habit.UserId == userId && ids.Contains(habit.Id),
                include, cancellationToken);
        if (needsReload)
            await repository.ReloadRangeAsync(habits.ToArray(), cancellationToken);
        var byId = habits.ToDictionary(habit => habit.Id);
        var failed = new List<BulkHabitItemResult>();
        var resolved = new List<(int Index, Habit Habit, HabitUpdateParams Update)>();
        for (var index = 0; index < items.Count; index++)
        {
            if (!byId.TryGetValue(items[index].HabitId, out var habit))
            {
                failed.Add(new BulkHabitItemResult(index, items[index].HabitId, BulkHabitItemStatus.NotFound,
                    ErrorMessages.HabitNotFound.Message, ErrorMessages.HabitNotFound.Code));
                continue;
            }
            var update = HabitUpdateValidation.ResolveUpdate(habit, items[index].Changes, today);
            if (update.IsFailure)
                failed.Add(Invalid(index, habit.Id, update));
            else
                resolved.Add((index, habit, update.Value));
        }

        var prepared = forWrite
            ? await PrepareReanchorsAsync(userId, resolved.Select(item => (item.Habit, item.Update)).ToList(),
                today, repository, dates, cancellationToken)
            : resolved.Select(item => (item.Habit, item.Update)).ToList();
        resolved = resolved.Select((item, position) => (item.Index, item.Habit, prepared[position].Update)).ToList();
        var links = await BulkHabitUpdateLinks.LoadAsync(ports, repository, userId, items,
            resolved.Select(item => item.Habit).ToList(), today, forWrite, cancellationToken);
        var related = links.HasTree ? null : await LoadRelatedAsync(userId, prepared, repository, cancellationToken);
        var valid = new List<PlannedItem>();
        foreach (var item in resolved)
        {
            var validation = await ValidateUpdateAsync(userId, item.Habit, item.Update, repository, related, cancellationToken);
            if (validation.IsFailure)
            {
                failed.Add(Invalid(item.Index, item.Habit.Id, validation));
                continue;
            }
            var linked = links.Check(item.Habit, item.Update, items[item.Index], userId);
            if (linked.Result.IsFailure)
                failed.Add(Invalid(item.Index, item.Habit.Id, linked.Result, linked.Field));
            else
                valid.Add(new PlannedItem(item.Index, item.Habit, item.Update, items[item.Index], linked.FinalParentId));
        }
        return new ItemsPlan(valid, failed, links);
    }

    private static BulkHabitItemResult Invalid(int index, Guid habitId, Result failure, string? field = null) =>
        new(index, habitId, BulkHabitItemStatus.Invalid, failure.Error, failure.ErrorCode, field);

    private async Task<Result> CheckGatesAsync(Guid userId,
        IReadOnlyList<(Habit Habit, HabitUpdateParams Update, Guid? FinalParentId)> updates, CancellationToken cancellationToken)
    {
        if (updates.Any(item => item.Update.SlipAlertEnabled == true && !item.Habit.SlipAlertEnabled))
        {
            var slipGate = await payGate.CanUseSlipAlerts(userId, cancellationToken);
            if (slipGate.IsFailure)
                return slipGate;
        }

        var liveRootEntries = updates.Count(item => HabitLiveRootEntry.FromUpdate(item.Habit, item.Update, item.FinalParentId));
        return liveRootEntries > 0 ? await payGate.CanCreateHabits(userId, liveRootEntries, cancellationToken) : Result.Success();
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "Bulk habit update chunk failed after {AppliedCount} of {TotalMatched} matches")]
    private static partial void LogChunkFailed(ILogger logger, int appliedCount, int totalMatched, Exception ex);

    private async Task<Result<int>> ApplyChunkAsync(
        Guid userId,
        IReadOnlyCollection<Guid> habitIds,
        BulkHabitChanges changes,
        DateOnly today,
        CancellationToken cancellationToken)
    {
        var needsReload = habitRepository is not ITrackedEntityLookup<Habit> tracked
            || tracked.HasTrackedEntities(habitIds);
        var habits = await habitRepository.FindTrackedAsync(
            habit => habit.UserId == userId && habitIds.Contains(habit.Id),
            query => query,
            cancellationToken);
        if (needsReload)
            await habitRepository.ReloadRangeAsync(habits.ToArray(), cancellationToken);
        var resolved = habits
            .Select(habit => (Habit: habit, Update: HabitUpdateValidation.ResolveUpdate(habit, changes, today)))
            .ToList();
        var failed = resolved.FirstOrDefault(item => item.Update.IsFailure).Update;
        if (failed is not null)
            return failed.PropagateError<int>();
        var updates = await PrepareReanchorsAsync(userId,
            resolved.Select(item => (item.Habit, Update: item.Update.Value)).ToList(), today, habitRepository,
            userDateService, cancellationToken);

        var validation = await ValidateUpdatesAsync(userId, updates, habitRepository, cancellationToken);
        if (validation.IsFailure)
            return validation.PropagateError<int>();

        var gated = await CheckGatesAsync(userId,
            updates.Select(item => (item.Habit, item.Update, item.Habit.ParentHabitId)).ToList(), cancellationToken);
        if (gated.IsFailure)
            return gated.PropagateError<int>();

        var resetReminderIds = new List<Guid>();
        foreach (var item in updates)
        {
            var setup = ReminderSetup.Of(item.Habit);
            item.Habit.Update(item.Update);
            if (setup.ChangedBy(item.Habit))
                resetReminderIds.Add(item.Habit.Id);
        }
        await SentReminderReset.ClearTodayAsync(sentReminderRepository, resetReminderIds, today, cancellationToken);

        if (updates.Count > 0)
            await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Success(updates.Count);
    }

    /// <summary>
    /// A reanchored schedule skips dates already logged from the account date onward and uses the account week start,
    /// so those logs and that setting load only for the habits whose update reanchors.
    /// </summary>
    private static async Task<List<(Habit Habit, HabitUpdateParams Update)>> PrepareReanchorsAsync(Guid userId,
        List<(Habit Habit, HabitUpdateParams Update)> updates, DateOnly today, IGenericRepository<Habit> habitRepository,
        IUserDateService userDateService, CancellationToken cancellationToken)
    {
        var reanchorIds = updates.Where(item => item.Habit.RequiresScheduleReanchor(item.Update))
            .Select(item => item.Habit.Id).ToArray();
        if (reanchorIds.Length == 0)
            return updates;

        await habitRepository.FindTrackedAsync(
            habit => habit.UserId == userId && reanchorIds.Contains(habit.Id),
            query => query.Include(habit => habit.Logs.Where(log => !log.IsDeleted && log.Date >= today)),
            cancellationToken);
        var weekStartDay = await userDateService.GetUserWeekStartDayAsync(userId, cancellationToken);
        return updates.Select(item => reanchorIds.Contains(item.Habit.Id)
            ? (item.Habit, item.Update with { WeekStartDay = weekStartDay })
            : item).ToList();
    }

    private static async Task<Result> ValidateUpdatesAsync(Guid userId,
        IReadOnlyList<(Habit Habit, HabitUpdateParams Update)> updates, IGenericRepository<Habit> repository,
        CancellationToken ct)
    {
        var related = await LoadRelatedAsync(userId, updates, repository, ct);
        foreach (var (habit, update) in updates)
        {
            var validation = await ValidateUpdateAsync(userId, habit, update, repository, related, ct);
            if (validation.IsFailure)
                return validation;
        }
        return Result.Success();
    }

    private static async Task<IReadOnlyList<Habit>> LoadRelatedAsync(Guid userId,
        IReadOnlyList<(Habit Habit, HabitUpdateParams Update)> updates, IGenericRepository<Habit> repository,
        CancellationToken ct) =>
        updates.Any(item => item.Update.Schedule != item.Habit.Schedule || item.Update.ResetCompletion)
            ? await HabitUpdateValidation.LoadRelatedAsync(updates.Select(item => item.Habit).ToList(), userId, repository, ct)
            : [];

    /// <summary>No related habits: the links of the call check the habit against its final place in the tree.</summary>
    private static async Task<Result> ValidateUpdateAsync(Guid userId, Habit habit, HabitUpdateParams update,
        IGenericRepository<Habit> repository, IReadOnlyList<Habit>? related, CancellationToken ct)
    {
        var validation = related is null
            ? await HabitUpdateValidation.ValidateFieldsAsync(userId, habit, update, repository, ct)
            : await HabitUpdateValidation.ValidateAsync(userId, habit, update, repository, ct, related);
        return validation.IsFailure ? validation : habit.ValidateUpdate(update);
    }
}
