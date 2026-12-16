using System.Linq.Expressions;
using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Orbit.Application.Common;
using Orbit.Application.Habits.Commands;
using Orbit.Application.Habits.Validators;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Tests.Commands.Habits;

public sealed class BulkUpdateHabitsItemsCommandTests
{
    private static readonly Guid UserId = Guid.NewGuid();
    private static readonly DateOnly Today = new(2026, 9, 11);
    private readonly IGenericRepository<Habit> _habitRepository = Substitute.For<IGenericRepository<Habit>>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();
    private readonly BulkUpdateHabitsCommandHandler _handler;

    public BulkUpdateHabitsItemsCommandTests()
    {
        var dates = Substitute.For<IUserDateService>();
        dates.GetUserTodayAsync(UserId, Arg.Any<CancellationToken>()).Returns(Today);
        var payGate = Substitute.For<IPayGateService>();
        payGate.CanCreateHabits(UserId, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(Result.Success());
        _unitOfWork.ExecuteInTransactionAsync(
                Arg.Any<Func<CancellationToken, Task<Result<int>>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task<Result<int>>>>(0)(call.ArgAt<CancellationToken>(1)));
        _handler = new BulkUpdateHabitsCommandHandler(_habitRepository, dates, payGate, _unitOfWork,
            new MemoryCache(new MemoryCacheOptions()), NullLogger<BulkUpdateHabitsCommandHandler>.Instance);
    }

    [Fact]
    public async Task EightyHabitsWithEightyTitles_RunOneTransactionOneLoadAndOneSave()
    {
        var habits = Habits(80);
        SetupHabits(habits);
        var items = habits.Select((habit, index) => Rename(habit.Id, $"New title {index}")).ToList();

        var result = await _handler.Handle(BulkUpdateHabitsCommand.ForItems(UserId, items), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value.AppliedCount.Should().Be(80);
        result.Value.Partial.Should().BeFalse();
        result.Value.Items.Should().HaveCount(80).And.OnlyContain(item => item.Status == BulkHabitItemStatus.Success);
        habits.Select(habit => habit.Title).Should().Equal(Enumerable.Range(0, 80).Select(index => $"New title {index}"));
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
        await _unitOfWork.Received(1).ExecuteInTransactionAsync(
            Arg.Any<Func<CancellationToken, Task<Result<int>>>>(), Arg.Any<CancellationToken>());
        await _habitRepository.Received(1).FindTrackedAsync(Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task OneUnknownHabitAmongEighty_AppliesTheOtherSeventyNineAndReportsTheUnknownOne()
    {
        var habits = Habits(79);
        SetupHabits(habits);
        var unknown = Guid.NewGuid();
        var items = habits.Select((habit, index) => Rename(habit.Id, $"New title {index}")).ToList();
        items.Insert(40, Rename(unknown, "Ghost"));

        var result = await _handler.Handle(BulkUpdateHabitsCommand.ForItems(UserId, items), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value.AppliedCount.Should().Be(79);
        result.Value.Partial.Should().BeTrue();
        var missing = result.Value.Items!.Single(item => item.Status != BulkHabitItemStatus.Success);
        (missing.Index, missing.HabitId, missing.Status).Should().Be((40, unknown, BulkHabitItemStatus.NotFound));
        habits.Should().OnlyContain(habit => habit.Title.StartsWith("New title"));
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RequireAll_RefusesTheWholeCallWithoutAWriteWhenOneItemFails()
    {
        var habits = Habits(3);
        SetupHabits(habits);
        var items = habits.Select(habit => Rename(habit.Id, "Changed")).Append(Rename(Guid.NewGuid(), "Ghost")).ToList();

        var result = await _handler.Handle(BulkUpdateHabitsCommand.ForItems(UserId, items, requireAll: true), CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        habits.Should().OnlyContain(habit => habit.Title != "Changed");
        await _unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AnInvalidItem_IsReportedAndTheValidItemsAreStillApplied()
    {
        var parent = Habit.Create(new HabitCreateParams(HabitSchedule.OneTime, UserId, "Parent", null, null, Today)).Value;
        var child = Habit.Create(new HabitCreateParams(HabitSchedule.OneTime, UserId, "Child", null, null, Today,
            ParentHabitId: parent.Id)).Value;
        var other = Habit.Create(new HabitCreateParams(HabitSchedule.OneTime, UserId, "Other", null, null, Today)).Value;
        SetupHabits(parent, child, other);
        _habitRepository.FindAsync(Arg.Any<Expression<Func<Habit, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(call => new[] { parent, child, other }.Where(call.Arg<Expression<Func<Habit, bool>>>().Compile()).ToList());
        _habitRepository.FindOneTrackedAsync(Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(), Arg.Any<CancellationToken>()).Returns(parent);
        var items = new List<BulkHabitItemChanges>
        {
            new(child.Id, new BulkHabitChanges(HasIsGeneral: true, IsGeneral: true)),
            Rename(other.Id, "Renamed")
        };

        var result = await _handler.Handle(BulkUpdateHabitsCommand.ForItems(UserId, items), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value.Items!.Select(item => item.Status).Should().Equal(BulkHabitItemStatus.Invalid, BulkHabitItemStatus.Success);
        result.Value.Items![0].Error.Should().Be(ErrorMessages.GeneralMismatchWithParent.Message);
        other.Title.Should().Be("Renamed");
        child.Schedule.Should().NotBe(HabitSchedule.General);
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(100, true)]
    [InlineData(101, false)]
    public void Validator_RefusesMoreThanOneHundredItemsWhole(int count, bool valid)
    {
        var items = Enumerable.Range(0, count).Select(index => Rename(Guid.NewGuid(), $"Title {index}")).ToList();

        var validation = new BulkUpdateHabitsCommandValidator().Validate(BulkUpdateHabitsCommand.ForItems(UserId, items));

        validation.IsValid.Should().Be(valid);
        if (!valid)
            validation.Errors.Should().ContainSingle().Which.ErrorMessage.Should().Contain("100");
    }

    [Fact]
    public void Validator_RefusesTheSameHabitTwiceAndAnItemWithoutChanges()
    {
        var id = Guid.NewGuid();

        new BulkUpdateHabitsCommandValidator().Validate(BulkUpdateHabitsCommand.ForItems(UserId,
            [Rename(id, "One"), Rename(id, "Two")])).IsValid.Should().BeFalse();
        new BulkUpdateHabitsCommandValidator().Validate(BulkUpdateHabitsCommand.ForItems(UserId,
            [new BulkHabitItemChanges(id, new BulkHabitChanges())])).IsValid.Should().BeFalse();
    }

    private static BulkHabitItemChanges Rename(Guid id, string title) =>
        new(id, new BulkHabitChanges(HasTitle: true, Title: title));

    private static Habit[] Habits(int count) => Enumerable.Range(0, count).Select(index =>
        Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, UserId, $"Habit {index}", FrequencyUnit.Day, 1, Today)).Value)
        .ToArray();

    private void SetupHabits(params Habit[] habits) =>
        _habitRepository.FindTrackedAsync(Arg.Any<Expression<Func<Habit, bool>>>(),
                Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>>(), Arg.Any<CancellationToken>())
            .Returns(call => habits.Where(call.ArgAt<Expression<Func<Habit, bool>>>(0).Compile()).ToList());
}
