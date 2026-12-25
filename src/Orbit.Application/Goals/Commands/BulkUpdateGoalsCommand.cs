using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Orbit.Application.Behaviors;
using Orbit.Application.Common;
using Orbit.Application.Goals.Services;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Goals.Commands;

/// <summary>One goal change. A null field keeps the current value, and a clear flag removes the description or the deadline. Fields apply first, then progress, then status.</summary>
public record BulkGoalUpdateItem(
    Guid GoalId,
    string? Title = null,
    string? Description = null,
    decimal? TargetValue = null,
    string? Unit = null,
    DateOnly? Deadline = null,
    decimal? CurrentValue = null,
    string? Note = null,
    GoalStatus? Status = null,
    bool ClearDescription = false,
    bool ClearDeadline = false)
{
    public bool HasFields => Title is not null || Description is not null || TargetValue is not null
        || Unit is not null || Deadline is not null || ClearDescription || ClearDeadline;
}

public record BulkUpdateGoalsCommand(
    Guid UserId,
    IReadOnlyList<BulkGoalUpdateItem> Items) : IRequest<Result<BulkGoalsResult>>, IConcurrencyRetryable, IIdempotentCommand, IIdempotencyFingerprint
{
    public string IdempotencyFingerprint => BulkItemsFingerprint.Of(Items);
}

public class BulkUpdateGoalsCommandHandler(
    GoalRepositories repos,
    IGoalCompletionService goalCompletionService,
    IUnitOfWork unitOfWork,
    IUserDateService userDateService,
    IMemoryCache cache) : IRequestHandler<BulkUpdateGoalsCommand, Result<BulkGoalsResult>>
{
    public async Task<Result<BulkGoalsResult>> Handle(BulkUpdateGoalsCommand request, CancellationToken cancellationToken)
    {
        var today = await userDateService.GetUserTodayAsync(request.UserId, cancellationToken);
        var ids = request.Items.Select(item => item.GoalId).Distinct().ToList();
        var goals = (await repos.Goals.FindTrackedAsync(
            g => ids.Contains(g.Id) && g.UserId == request.UserId,
            q => q.Include(g => g.Habits),
            cancellationToken)).ToDictionary(g => g.Id);

        var results = new List<BulkGoalItemResult>(request.Items.Count);
        var completedIds = new HashSet<Guid>();
        for (var index = 0; index < request.Items.Count; index++)
        {
            var item = request.Items[index];
            if (!goals.TryGetValue(item.GoalId, out var goal))
            {
                results.Add(BulkGoalItemResult.Missing(index, item.GoalId));
                continue;
            }

            var error = await ApplyAsync(goal, item, today, completedIds, cancellationToken);
            if (goal.Status != GoalStatus.Completed)
                completedIds.Remove(goal.Id);
            results.Add(error is null
                ? BulkGoalItemResult.Ok(index, item.GoalId)
                : BulkGoalItemResult.Rejected(index, item.GoalId, error));
        }

        var result = new BulkGoalsResult(results);
        if (result.AppliedCount == 0)
            return Result.Success(result);

        if (completedIds.Count > 0)
            await goalCompletionService.SaveCompletedGoalsAsync(request.UserId, completedIds, cancellationToken);
        else
            await unitOfWork.SaveChangesAsync(cancellationToken);

        await CacheInvalidationHelper.InvalidateUserAiCachesAsync(cache, request.UserId, today);
        return Result.Success(result);
    }

    /// <summary>The chat check: every goal belongs to the user and is not deleted, and each item passes the same rules as the handler.</summary>
    internal static async Task<Result> CheckArgumentsAsync(
        BulkUpdateGoalsCommand command, IGenericRepository<Goal> goalRepository, IUserDateService userDateService, CancellationToken ct)
    {
        var ids = command.Items.Select(item => item.GoalId).Distinct().ToList();
        var goals = await goalRepository.FindAsync(g => g.UserId == command.UserId && !g.IsDeleted && ids.Contains(g.Id), ct);
        var resolved = OwnershipValidation.AllResolved(ids, goals, g => g.Id, ErrorMessages.GoalNotFound);
        if (resolved.IsFailure)
            return resolved;
        var today = await userDateService.GetUserTodayAsync(command.UserId, ct);
        var byId = goals.ToDictionary(g => g.Id);
        foreach (var item in command.Items)
            if (Validate(byId[item.GoalId], item, today) is { } error)
                return Result.Failure(error);
        return Result.Success();
    }

    private async Task<string?> ApplyAsync(
        Goal goal, BulkGoalUpdateItem item, DateOnly today, HashSet<Guid> completedIds, CancellationToken cancellationToken)
    {
        var rejection = Validate(goal, item, today);
        if (rejection is not null)
            return rejection;

        if (item.HasFields)
        {
            var currentValue = goal.CurrentValue;
            var edit = goal.Update(item.Title ?? goal.Title,
                item.ClearDescription ? null : item.Description ?? goal.Description,
                item.TargetValue ?? goal.TargetValue, item.Unit ?? goal.Unit,
                item.ClearDeadline ? null : item.Deadline ?? goal.Deadline);
            if (edit.IsFailure)
                return edit.Error;
            if (edit.Value == GoalEditTransition.Completed)
            {
                await repos.ProgressLogs.AddAsync(GoalProgressLog.Create(goal.Id, currentValue, currentValue), cancellationToken);
                completedIds.Add(goal.Id);
            }
        }

        if (item.CurrentValue is { } newValue)
        {
            var previousValue = goal.CurrentValue;
            var progress = goal.UpdateProgress(newValue);
            if (progress.IsFailure)
                return progress.Error;
            await repos.ProgressLogs.AddAsync(GoalProgressLog.Create(goal.Id, previousValue, newValue, item.Note), cancellationToken);
            if (progress.Value)
                completedIds.Add(goal.Id);
        }

        return item.Status is { } target && goal.Status != target ? ApplyStatus(goal, target, completedIds) : null;
    }

    /// <summary>Runs every check that can fail before the first change, so a rejected item leaves its goal untouched.</summary>
    internal static string? Validate(Goal goal, BulkGoalUpdateItem item, DateOnly today)
    {
        if (!item.HasFields && item.CurrentValue is null && item.Status is null)
            return "Provide a field, a progress value or a status to change.";
        if (item.Description is not null && item.ClearDescription)
            return "Send a description or clearDescription, never both.";
        if (item.Deadline is not null && item.ClearDeadline)
            return "Send a deadline or clearDeadline, never both.";
        if (item.Title is { Length: > AppConstants.MaxGoalTitleLength })
            return DomainErrors.GoalTitleTooLong.Message;
        if (item.Unit is { Length: > AppConstants.MaxGoalUnitLength })
            return DomainErrors.GoalUnitTooLong.Message;
        if (item.Description is { Length: > AppConstants.MaxGoalDescriptionLength })
            return DomainErrors.GoalDescriptionTooLong.Message;
        if (item.Note is { Length: > AppConstants.MaxGoalProgressNoteLength })
            return $"Keep the progress note to {AppConstants.MaxGoalProgressNoteLength} characters.";
        if (item.Status is { } defined && !Enum.IsDefined(defined))
            return ErrorMessages.InvalidGoalStatus.Message;
        if (item.Deadline is { } deadline && deadline < today && deadline != goal.Deadline)
            return ErrorMessages.DeadlineInPast.Message;

        var statusAfterFields = StatusAfterFields(goal, item);
        if (item.CurrentValue is { } value)
        {
            if (statusAfterFields != goal.Status)
                return "Change the fields and the progress of a goal in separate items.";
            var progressCheck = goal.CheckProgress(value);
            if (progressCheck.IsFailure)
                return progressCheck.Error;
        }

        var statusCheck = item.Status is { } status && !item.HasFields && item.CurrentValue is null
            ? goal.CheckStatusChange(status) : Result.Success();
        return statusCheck.IsFailure ? statusCheck.Error : null;
    }

    private static GoalStatus StatusAfterFields(Goal goal, BulkGoalUpdateItem item)
    {
        if (item.TargetValue is not { } target || target == goal.TargetValue)
            return goal.Status;
        return goal.Status switch
        {
            GoalStatus.Active when goal.CurrentValue >= target => GoalStatus.Completed,
            GoalStatus.Completed when goal.CurrentValue < target => GoalStatus.Active,
            _ => goal.Status
        };
    }

    private static string? ApplyStatus(Goal goal, GoalStatus target, HashSet<Guid> completedIds)
    {
        var result = target switch
        {
            GoalStatus.Completed => goal.MarkCompleted(),
            GoalStatus.Abandoned => goal.MarkAbandoned(),
            GoalStatus.Active => goal.Reactivate(),
            _ => Result.Failure(ErrorMessages.InvalidGoalStatus)
        };
        if (result.IsSuccess && target == GoalStatus.Completed)
            completedIds.Add(goal.Id);
        return result.IsFailure ? result.Error : null;
    }
}
