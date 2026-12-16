using MediatR;
using Microsoft.Extensions.Caching.Memory;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Domain.ValueObjects;

namespace Orbit.Application.Habits.Commands;

public record BulkChecklistItem(Guid HabitId, IReadOnlyList<ChecklistItem> ChecklistItems) : IBulkHabitItem;

public record BulkUpdateChecklistCommand(
    Guid UserId,
    IReadOnlyList<BulkChecklistItem> Items) : IRequest<Result<BulkUpdateChecklistResult>>, IBulkHabitCommand<BulkChecklistItem>;

public record BulkUpdateChecklistResult(IReadOnlyList<BulkChecklistItemResult> Results);

public record BulkChecklistItemResult(
    int Index,
    BulkItemStatus Status,
    Guid HabitId,
    string? Error = null,
    string? ErrorCode = null) : IBulkItemResult;

/// <summary>
/// Replaces the checklist of many habits, each with its own list, with one load of the habits and one save.
/// A list over the item limit or with a text over the length limit fails only its own item.
/// </summary>
public class BulkUpdateChecklistCommandHandler(
    IGenericRepository<Habit> habitRepository,
    IUnitOfWork unitOfWork,
    IUserDateService userDateService,
    IMemoryCache cache) : IRequestHandler<BulkUpdateChecklistCommand, Result<BulkUpdateChecklistResult>>
{
    public async Task<Result<BulkUpdateChecklistResult>> Handle(BulkUpdateChecklistCommand request, CancellationToken cancellationToken)
    {
        var ids = request.Items.Select(item => item.HabitId).Distinct().ToList();
        var habits = (await habitRepository.FindTrackedAsync(
            habit => ids.Contains(habit.Id) && habit.UserId == request.UserId, cancellationToken)).ToDictionary(habit => habit.Id);

        var results = new List<BulkChecklistItemResult>();
        for (var index = 0; index < request.Items.Count; index++)
        {
            var item = request.Items[index];
            if (!habits.TryGetValue(item.HabitId, out var habit))
                results.Add(Failed(index, item, ErrorMessages.HabitNotFound.Message, ErrorMessages.HabitNotFound.Code));
            else if (item.ChecklistItems.Count > AppConstants.MaxChecklistItems)
                results.Add(Failed(index, item, $"A checklist can have at most {AppConstants.MaxChecklistItems} items", ValidationErrorCodes.ChecklistItemLimit));
            else if (item.ChecklistItems.Any(entry => entry.Text.Length > AppConstants.MaxChecklistItemTextLength))
                results.Add(Failed(index, item, $"Shorten each checklist item to {AppConstants.MaxChecklistItemTextLength} characters or fewer", ValidationErrorCodes.ChecklistItemLength));
            else
            {
                habit.UpdateChecklist(item.ChecklistItems);
                results.Add(new(index, BulkItemStatus.Success, item.HabitId));
            }
        }

        if (results.Any(result => result.Status == BulkItemStatus.Success))
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
            var today = await userDateService.GetUserTodayAsync(request.UserId, cancellationToken);
            await CacheInvalidationHelper.InvalidateUserAiCachesAsync(cache, request.UserId, today);
        }
        return Result.Success(new BulkUpdateChecklistResult(results));
    }

    private static BulkChecklistItemResult Failed(int index, BulkChecklistItem item, string error, string code) =>
        new(index, BulkItemStatus.Failed, item.HabitId, error, code);
}
