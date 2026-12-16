using System.Linq.Expressions;
using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;
using Orbit.Application.Common;
using Orbit.Application.Goals.Services;
using Orbit.Application.Habits.Commands;
using Orbit.Application.Habits.Validators;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Habits;

public class BulkRestoreHabitsCommandHandlerTests
{
    private static readonly Guid UserId = Guid.NewGuid();
    private static readonly DateOnly Today = new(2026, 3, 20);
    private static readonly DateTime DeletedAt = new(2026, 3, 20, 10, 0, 0, DateTimeKind.Utc);

    private readonly IGenericRepository<Habit> _habitRepo = Substitute.For<IGenericRepository<Habit>>();
    private readonly IPayGateService _payGate = Substitute.For<IPayGateService>();
    private readonly IUserStreakService _streaks = Substitute.For<IUserStreakService>();
    private readonly IGoalCompletionService _goals = Substitute.For<IGoalCompletionService>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();
    private readonly IUserDateService _dates = Substitute.For<IUserDateService>();
    private readonly BulkRestoreHabitsCommandHandler _handler;

    public BulkRestoreHabitsCommandHandlerTests()
    {
        _handler = new BulkRestoreHabitsCommandHandler(
            _habitRepo, _payGate, _streaks, _goals, _unitOfWork, _dates,
            new MemoryCache(new MemoryCacheOptions()));
        _unitOfWork.ExecuteInTransactionAsync(
                Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task>>(0)(
                call.ArgAt<CancellationToken>(1)));
        _payGate.CanCreateHabits(UserId, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(Result.Success());
        _dates.GetUserTodayAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Today);
        _streaks.RecalculateAsync(UserId, cancellationToken: Arg.Any<CancellationToken>())
            .Returns(new UserStreakState(0, 0, null));
    }

    private static Habit DeletedHabit(string title = "Habit", Guid? parentId = null, DateTime? deletedAt = null)
    {
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring,
            UserId, title, FrequencyUnit.Day, 1, DueDate: Today, ParentHabitId: parentId)).Value;
        habit.SoftDelete(deletedAt ?? DeletedAt);
        return habit;
    }

    private void SetupDeleted(IReadOnlyCollection<Habit> habits) =>
        _habitRepo.FindTrackedIgnoringFiltersAsync(
                Arg.Any<Expression<Func<Habit, bool>>>(),
                Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>>(),
                Arg.Any<CancellationToken>())
            .Returns(call => habits.Where(call.ArgAt<Expression<Func<Habit, bool>>>(0).Compile()).ToList());

    [Theory]
    [InlineData(10)]
    [InlineData(80)]
    public async Task Handle_ManyHabits_RunsOneLoadOneTransactionAndTheSameSaves(int count)
    {
        var habits = Enumerable.Range(0, count).Select(index => DeletedHabit($"Habit {index}")).ToList();
        SetupDeleted(habits);

        var result = await _handler.Handle(
            new BulkRestoreHabitsCommand(UserId, habits.Select(h => h.Id).ToList()), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value.Results.Should().HaveCount(count)
            .And.OnlyContain(item => item.Status == BulkItemStatus.Success);
        habits.Should().OnlyContain(habit => !habit.IsDeleted);
        await _habitRepo.Received(1).FindTrackedIgnoringFiltersAsync(
            Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>>(),
            Arg.Any<CancellationToken>());
        await _unitOfWork.Received(1).ExecuteInTransactionAsync(
            Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>());
        await _unitOfWork.Received(2).SaveChangesAsync(Arg.Any<CancellationToken>());
        await _payGate.Received(1).CanCreateHabits(UserId, count, Arg.Any<CancellationToken>());
        await _streaks.Received(1).RecalculateAsync(UserId, cancellationToken: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_UnknownIdAmongEighty_ReportsItAndRestoresTheOthers()
    {
        var habits = Enumerable.Range(0, 79).Select(index => DeletedHabit($"Habit {index}")).ToList();
        SetupDeleted(habits);
        var unknown = Guid.NewGuid();
        var ids = habits.Select(h => h.Id).Append(unknown).ToList();

        var result = await _handler.Handle(new BulkRestoreHabitsCommand(UserId, ids), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value.Results.Should().HaveCount(80);
        var failed = result.Value.Results.Single(item => item.Status == BulkItemStatus.Failed);
        failed.HabitId.Should().Be(unknown);
        failed.Index.Should().Be(79);
        failed.ErrorCode.Should().Be(ErrorMessages.HabitNotFound.Code);
        habits.Should().OnlyContain(habit => !habit.IsDeleted);
        await _unitOfWork.Received(2).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_LiveHabit_IsNotFoundAndWritesNothing()
    {
        var live = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, UserId, "Live", FrequencyUnit.Day, 1, Today)).Value;
        SetupDeleted([]);

        var result = await _handler.Handle(
            new BulkRestoreHabitsCommand(UserId, [live.Id]), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value.Results.Single().Status.Should().Be(BulkItemStatus.Failed);
        await _unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
        await _streaks.DidNotReceive().RecalculateAsync(Arg.Any<Guid>(), cancellationToken: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_Parent_RestoresTheSubHabitsThatTheSameDeleteCascaded()
    {
        var parent = DeletedHabit("Parent");
        var child = DeletedHabit("Child", parent.Id);
        var grandChild = DeletedHabit("Grand child", child.Id);
        var earlier = DeletedHabit("Deleted earlier", parent.Id, DeletedAt.AddDays(-2));
        SetupDeleted([parent, child, grandChild, earlier]);

        var result = await _handler.Handle(
            new BulkRestoreHabitsCommand(UserId, [parent.Id]), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        parent.IsDeleted.Should().BeFalse();
        child.IsDeleted.Should().BeFalse();
        grandChild.IsDeleted.Should().BeFalse();
        earlier.IsDeleted.Should().BeTrue("another action deleted it");
        result.Value.Results.Single().CascadedHabitIds.Should().BeEquivalentTo([child.Id, grandChild.Id]);
    }

    [Fact]
    public async Task Handle_ParentAndItsChildInOneCall_RestoresBothOnce()
    {
        var parent = DeletedHabit("Parent");
        var child = DeletedHabit("Child", parent.Id);
        SetupDeleted([parent, child]);

        var result = await _handler.Handle(
            new BulkRestoreHabitsCommand(UserId, [parent.Id, child.Id]), CancellationToken.None);

        result.Value.Results.Should().OnlyContain(item => item.Status == BulkItemStatus.Success);
        parent.IsDeleted.Should().BeFalse();
        child.IsDeleted.Should().BeFalse();
        await _payGate.Received(1).CanCreateHabits(UserId, 1, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_PayGateRefuses_RestoresNothing()
    {
        var habits = Enumerable.Range(0, 5).Select(index => DeletedHabit($"Habit {index}")).ToList();
        SetupDeleted(habits);
        _payGate.CanCreateHabits(UserId, 5, Arg.Any<CancellationToken>())
            .Returns(Result.Failure(ErrorMessages.HabitLimitReached.Format(3)));

        var result = await _handler.Handle(
            new BulkRestoreHabitsCommand(UserId, habits.Select(h => h.Id).ToList()), CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.ErrorCode.Should().Be(ErrorMessages.HabitLimitReached.Code);
        habits.Should().OnlyContain(habit => habit.IsDeleted);
        await _unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_SubHabit_NeedsNoRootAllowance()
    {
        var parent = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, UserId, "Live parent", FrequencyUnit.Day, 1, Today)).Value;
        var child = DeletedHabit("Child", parent.Id);
        SetupDeleted([child]);

        var result = await _handler.Handle(
            new BulkRestoreHabitsCommand(UserId, [child.Id]), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        child.IsDeleted.Should().BeFalse();
        await _payGate.DidNotReceive().CanCreateHabits(Arg.Any<Guid>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Validator_RefusesOneOverTheMaximumWhole()
    {
        var validator = new BulkRestoreHabitsCommandValidator();
        var atMaximum = Enumerable.Range(0, AppConstants.MaxBulkOperationSize).Select(_ => Guid.NewGuid()).ToList();

        validator.Validate(new BulkRestoreHabitsCommand(UserId, atMaximum)).IsValid.Should().BeTrue();

        var refused = validator.Validate(new BulkRestoreHabitsCommand(UserId, [.. atMaximum, Guid.NewGuid()]));
        refused.IsValid.Should().BeFalse();
        refused.Errors.Should().ContainSingle()
            .Which.ErrorCode.Should().Be(ValidationErrorCodes.BulkRestoreHabitLimit);
        validator.Validate(new BulkRestoreHabitsCommand(UserId, [])).IsValid.Should().BeFalse();
    }
}
