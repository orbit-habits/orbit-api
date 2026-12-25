using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Orbit.Application.Common;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Habits.Commands;

public record DeleteHabitCommand(
    Guid UserId,
    Guid HabitId) : IRequest<Result>;

public class DeleteHabitCommandHandler(
    IGenericRepository<Habit> habitRepository,
    IUserStreakService userStreakService,
    IUnitOfWork unitOfWork,
    IUserDateService userDateService,
    IMemoryCache cache) : IRequestHandler<DeleteHabitCommand, Result>
{
    public async Task<Result> Handle(DeleteHabitCommand request, CancellationToken cancellationToken)
    {
        /**
         * A soft delete removes occurrences from the schedule a streak repair decides eligibility
         * from, so it commits inside HabitCeilingLock like every other writer of that state.
         */
        var result = await HabitCeilingLock.ExecuteAsync(
            unitOfWork,
            request.UserId,
            transactionToken => DeleteSubtreeAsync(request, transactionToken),
            cancellationToken);

        if (result.IsFailure)
            return result;

        var today = await userDateService.GetUserTodayAsync(request.UserId, cancellationToken);
        await CacheInvalidationHelper.InvalidateUserAiCachesAsync(cache, request.UserId, today);

        return Result.Success();
    }

    private async Task<Result> DeleteSubtreeAsync(DeleteHabitCommand request, CancellationToken cancellationToken)
    {
        var branch = await HabitBranch.LoadTrackedAsync(
            habitRepository, request.UserId, [request.HabitId], query => query.Include(h => h.Goals), cancellationToken);
        var habit = branch.FirstOrDefault(h => h.Id == request.HabitId);
        if (habit is null)
            return Result.Failure(ErrorMessages.HabitNotFound);

        var childrenByParentId = branch.ToLookup(h => h.ParentHabitId);

        var deletedAtUtc = DateTime.UtcNow;
        HabitHierarchy.SoftDeleteSubtree(habit, childrenByParentId, new HashSet<Guid>(), deletedAtUtc);

        await unitOfWork.SaveChangesAsync(cancellationToken);
        await ConcurrencyRetry.SaveWithRetryAsync(
            unitOfWork,
            ct => userStreakService.RecalculateAsync(request.UserId, cancellationToken: ct),
            cancellationToken);

        return Result.Success();
    }
}
