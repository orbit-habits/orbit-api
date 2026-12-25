using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Orbit.Application.Common;
using Orbit.Application.Goals.Services;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Habits.Commands;

public record DuplicateHabitCommand(
    Guid UserId,
    Guid HabitId) : IRequest<Result<Guid>>, IIdempotentCommand;

public class DuplicateHabitCommandHandler(
    IGenericRepository<Habit> habitRepository,
    IGenericRepository<HabitLog> habitLogRepository,
    IPayGateService payGateService,
    IUnitOfWork unitOfWork,
    IUserDateService userDateService,
    IGoalCompletionService goalCompletionService,
    IMemoryCache cache) : IRequestHandler<DuplicateHabitCommand, Result<Guid>>
{
    public Task<Result<Guid>> Handle(DuplicateHabitCommand request, CancellationToken cancellationToken) =>
        HabitCeilingLock.ExecuteAsync(
            unitOfWork,
            request.UserId,
            ct => HandleLockedAsync(request, ct),
            cancellationToken);

    private async Task<Result<Guid>> HandleLockedAsync(
        DuplicateHabitCommand request,
        CancellationToken cancellationToken)
    {
        var branch = await HabitBranch.LoadTrackedAsync(
            habitRepository, request.UserId, [request.HabitId], q => q.Include(h => h.Tags).Include(h => h.Goals), cancellationToken);
        var original = branch.FirstOrDefault(h => h.Id == request.HabitId);
        if (original is null)
            return Result.Failure<Guid>(ErrorMessages.HabitNotFound);

        var today = await userDateService.GetUserTodayAsync(request.UserId, cancellationToken);
        if (HasEnded(original, today))
            return Result.Failure<Guid>(ErrorMessages.HabitEnded);

        var canCreate = await payGateService.CanCreateHabits(request.UserId, 1, cancellationToken);
        if (!canCreate.IsSuccess) return canCreate.PropagateError<Guid>();

        var childLookup = branch.ToLookup(h => h.ParentHabitId);
        var nextRootPosition = await HabitBranch.NextPositionAsync(
            habitRepository, request.UserId, original.ParentHabitId, cancellationToken);

        var completionLogsBySourceId = await LoadCompletionLogs(original, childLookup, cancellationToken);

        var slipAlerts = await CanCopySlipAlertsAsync(
            payGateService, request.UserId, EnumerateSubtree(original, childLookup), cancellationToken);
        var context = new CopyContext(completionLogsBySourceId, slipAlerts);
        var rootCopy = CloneHabit(original, original.ParentHabitId, nextRootPosition, context);
        if (rootCopy.IsFailure)
            return rootCopy.PropagateError<Guid>();

        await habitRepository.AddAsync(rootCopy.Value, cancellationToken);
        context.LinkGoals(original, rootCopy.Value);

        await DuplicateChildren(original.Id, rootCopy.Value.Id, childLookup, context, habitRepository, cancellationToken);

        await SaveAsync(context, request.UserId, today, goalCompletionService, unitOfWork, cancellationToken);

        await CacheInvalidationHelper.InvalidateUserAiCachesAsync(cache, request.UserId, today);

        return Result.Success(rootCopy.Value.Id);
    }

    private async Task<Dictionary<Guid, HabitLog>> LoadCompletionLogs(
        Habit original,
        ILookup<Guid?, Habit> childLookup,
        CancellationToken cancellationToken)
    {
        var completedOneTimeIds = EnumerateSubtree(original, childLookup)
            .Where(h => (h.Schedule is HabitSchedule.OneTime or HabitSchedule.General) && h.IsCompleted)
            .Select(h => h.Id)
            .ToHashSet();

        if (completedOneTimeIds.Count == 0)
            return new Dictionary<Guid, HabitLog>();

        var completionLogs = await habitLogRepository.FindAsync(
            l => completedOneTimeIds.Contains(l.HabitId) && l.Value > 0,
            cancellationToken);

        return completionLogs
            .GroupBy(l => l.HabitId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(l => l.Date).First());
    }

    internal static IEnumerable<Habit> EnumerateSubtree(Habit root, ILookup<Guid?, Habit> childLookup)
    {
        yield return root;
        foreach (var child in childLookup[root.Id])
            foreach (var descendant in EnumerateSubtree(child, childLookup))
                yield return descendant;
    }

    internal static async Task DuplicateChildren(
        Guid originalParentId,
        Guid newParentId,
        ILookup<Guid?, Habit> childLookup,
        CopyContext context,
        IGenericRepository<Habit> repository,
        CancellationToken cancellationToken)
    {
        var childPosition = 0;
        foreach (var child in childLookup[originalParentId].OrderBy(h => h.Position ?? int.MaxValue).ThenBy(h => h.CreatedAtUtc))
        {
            var childCopy = CloneHabit(child, newParentId, childPosition++, context);
            if (childCopy.IsFailure) continue;

            await repository.AddAsync(childCopy.Value, cancellationToken);
            context.LinkGoals(child, childCopy.Value);

            await DuplicateChildren(child.Id, childCopy.Value.Id, childLookup, context, repository, cancellationToken);
        }
    }

    internal static Result<Habit> CloneHabit(
        Habit source,
        Guid? parentHabitId,
        int position,
        CopyContext context)
    {
        var created = Habit.Create(new HabitCreateParams(source.Schedule,
            source.UserId,
            source.Title,
            source.FrequencyUnit,
            source.FrequencyQuantity,
            source.NextDueDate,
            source.Description,
            Emoji: source.Emoji,
            Days: source.Days.ToList(),
            IsBadHabit: source.IsBadHabit,
            DueTime: source.DueTime,
            DueEndTime: source.DueEndTime,
            ParentHabitId: parentHabitId,
            ChecklistItems: source.ChecklistItems,
            EndDate: source.EndDate,
            ScheduledReminders: source.ScheduledReminders,
            RelativeReminders: source.RelativeReminders,
            RepeatReminder: source.RepeatReminder is { } repeat ? repeat with { StartAtUtc = null } : null,
            ReminderEnabled: source.ReminderEnabled,
            ReminderTimes: source.ReminderTimes,
            SlipAlertEnabled: source.SlipAlertEnabled && context.SlipAlertsAllowed,
            Position: position,
            IntervalWeeks: source.IntervalWeeks,
            MonthDays: source.MonthDays,
            OriginalDayOfMonth: source.OriginalDayOfMonth));

        if (created.IsFailure)
            return created;

        foreach (var tag in source.Tags)
            created.Value.AddTag(tag);

        if (!context.CompletionLogs.TryGetValue(source.Id, out var completionLog))
            return created;

        var replayed = created.Value.Log(completionLog.Date, completionLog.Note);
        return replayed.IsFailure ? replayed.PropagateError<Habit>() : created;
    }

    /// <summary>True when the end date stops every further day of a repeating habit. A copy of it could never come due.</summary>
    internal static bool HasEnded(Habit habit, DateOnly today) =>
        habit.EndDate is { } end && (end < today || habit.NextDueDate > end);

    /// <summary>The slip switch is a Pro feature. A copy on a plan without it keeps everything but the switch.</summary>
    internal static async Task<bool> CanCopySlipAlertsAsync(
        IPayGateService payGate, Guid userId, IEnumerable<Habit> sources, CancellationToken cancellationToken) =>
        sources.Any(source => source.SlipAlertEnabled)
        && (await payGate.CanUseSlipAlerts(userId, cancellationToken)).IsSuccess;

    /// <summary>A copy with goals changes the value of these goals, so they save together with it.</summary>
    internal static async Task SaveAsync(
        CopyContext context, Guid userId, DateOnly today, IGoalCompletionService goalCompletion, IUnitOfWork unitOfWork,
        CancellationToken cancellationToken)
    {
        if (context.LinkedGoalIds.Count > 0)
            await goalCompletion.SyncDerivedGoalsAsync(userId, context.LinkedGoalIds, today, cancellationToken: cancellationToken);
        else
            await unitOfWork.SaveChangesAsync(cancellationToken);
    }

    internal sealed record CopyContext(IReadOnlyDictionary<Guid, HabitLog> CompletionLogs, bool SlipAlertsAllowed)
    {
        public HashSet<Guid> LinkedGoalIds { get; } = [];

        public void LinkGoals(Habit source, Habit copy)
        {
            foreach (var goal in source.Goals.Where(goal => !goal.IsDeleted).ToList())
            {
                copy.AddGoal(goal);
                LinkedGoalIds.Add(goal.Id);
            }
        }
    }
}
