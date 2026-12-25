using MediatR;
using Microsoft.EntityFrameworkCore;
using Orbit.Application.Common;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Habits.Commands;

public record MoveHabitParentCommand(
    Guid UserId,
    Guid HabitId,
    Guid? ParentId) : IRequest<Result>;

public class MoveHabitParentCommandHandler(
    IGenericRepository<Habit> habitRepository,
    IUnitOfWork unitOfWork,
    IAppConfigService appConfigService,
    IPayGateService payGate) : IRequestHandler<MoveHabitParentCommand, Result>
{
    public Task<Result> Handle(MoveHabitParentCommand request, CancellationToken cancellationToken) =>
        HabitCeilingLock.ExecuteEntryAsync(
            unitOfWork,
            request.UserId,
            payGate,
            ct => LoadHabitAsync(request, ct),
            habit => HabitLiveRootEntry.FromPromotion(habit, request.ParentId),
            (habit, ct) => MoveAsync(request, habit, ct),
            cancellationToken);

    private async Task<Result<Habit>> LoadHabitAsync(
        MoveHabitParentCommand request,
        CancellationToken cancellationToken)
    {
        var habit = await habitRepository.FindOneTrackedAsync(
            h => h.Id == request.HabitId && h.UserId == request.UserId,
            q => q.Include(h => h.Children),
            cancellationToken);

        if (habit is null)
            return Result.Failure<Habit>(ErrorMessages.HabitNotFound);

        return Result.Success(habit);
    }

    private async Task<Result> MoveAsync(
        MoveHabitParentCommand request,
        Habit habit,
        CancellationToken cancellationToken)
    {
        if (request.ParentId is null)
        {
            habit.SetParentHabitId(null);
            await unitOfWork.SaveChangesAsync(cancellationToken);
            return Result.Success();
        }

        var parent = await habitRepository.FindOneTrackedAsync(
            h => h.Id == request.ParentId && h.UserId == request.UserId,
            cancellationToken: cancellationToken);
        var validation = await ValidateMoveAsync(request, habit, parent, habitRepository, appConfigService, cancellationToken);
        if (validation.IsFailure)
            return validation;

        habit.SetParentHabitId(request.ParentId);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }

    internal static async Task<Result> CheckArgumentsAsync(MoveHabitParentCommand request,
        IGenericRepository<Habit> repository, IAppConfigService config, CancellationToken ct)
    {
        var matches = await repository.FindAsync(h => h.Id == request.HabitId && h.UserId == request.UserId, ct);
        var habit = matches.FirstOrDefault();
        if (habit is null)
            return Result.Failure(ErrorMessages.HabitNotFound);
        if (request.ParentId is null)
            return Result.Success();
        var parents = await repository.FindAsync(h => h.Id == request.ParentId && h.UserId == request.UserId, ct);
        return await ValidateMoveAsync(request, habit, parents.FirstOrDefault(), repository, config, ct);
    }

    internal static async Task<Result> ValidateMoveAsync(MoveHabitParentCommand request, Habit habit, Habit? parent,
        IGenericRepository<Habit> repository, IAppConfigService config, CancellationToken ct, bool? finalIsGeneral = null)
    {
        var early = ValidateMoveTarget(request, parent);
        if (early.IsFailure)
            return early;
        var isGeneral = finalIsGeneral ?? habit.Schedule == HabitSchedule.General;
        if ((parent!.Schedule == HabitSchedule.General) != isGeneral)
            return Result.Failure(ErrorMessages.GeneralMismatchWithParent);

        var parentsById = await HabitBranch.UpwardAsync(repository, request.UserId, [new(parent.Id, parent.ParentHabitId)], ct);
        await HabitBranch.AddDownwardAsync(repository, request.UserId, request.HabitId, parentsById, ct);
        var maxDepth = await config.GetAsync(AppConfigKeys.MaxHabitDepth, AppConstants.MaxHabitDepth, ct);
        var move = ValidateMoveCore(request, habit, parent, isGeneral, parent.Schedule == HabitSchedule.General,
            parentsById, maxDepth);
        if (move.IsFailure || habit.ParentHabitId == parent.Id)
            return move;
        return (await HabitBranch.SubHabitsAsync(repository, request.UserId, parent.Id, ct)).Count >= AppConstants.MaxSubHabits
            ? Result.Failure(ErrorCopy.English(ValidationErrorCodes.SubHabitLimit), ValidationErrorCodes.SubHabitLimit)
            : Result.Success();
    }

    private static Result ValidateMoveTarget(MoveHabitParentCommand request, Habit? parent)
    {
        if (request.ParentId == request.HabitId)
            return Result.Failure(ErrorMessages.SelfParent);
        if (request.ParentId == Guid.Empty || parent is null || parent.IsDeleted || parent.UserId != request.UserId)
            return Result.Failure(ErrorMessages.TargetParentNotFound);
        return Result.Success();
    }

    /// <summary>
    /// The move rules over a habit tree that the caller holds: the target, the general match, the cycle and the depth.
    /// A bulk call passes its own tree, with the moves of the items before it applied.
    /// </summary>
    internal static Result ValidateMoveCore(MoveHabitParentCommand request, Habit habit, Habit? parent,
        bool finalIsGeneral, bool parentIsGeneral, IReadOnlyDictionary<Guid, Guid?> parentsById, int maxDepth)
    {
        var target = ValidateMoveTarget(request, parent);
        if (target.IsFailure)
            return target;
        if (parentIsGeneral != finalIsGeneral)
            return Result.Failure(ErrorMessages.GeneralMismatchWithParent);

        if (HabitHierarchy.WouldCreateCycle(request.HabitId, parent!.Id, parentsById))
            return Result.Failure(ErrorMessages.CircularReference);

        var parentDepth = HabitHierarchy.GetDepth(parent.Id, parentsById);
        var subtreeHeight = HabitHierarchy.GetSubtreeHeight(request.HabitId, parentsById);
        if (parentDepth + 1 + subtreeHeight > maxDepth - 1)
            return Result.Failure(ErrorMessages.MaxDepthReached.Format(maxDepth));

        return Result.Success();
    }

}
