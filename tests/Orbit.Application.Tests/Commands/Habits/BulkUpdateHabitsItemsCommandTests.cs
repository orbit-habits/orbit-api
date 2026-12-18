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
    private readonly IGenericRepository<User> _users = Substitute.For<IGenericRepository<User>>();
    private readonly IAppConfigService _config = Substitute.For<IAppConfigService>();
    private readonly IUserDateService _dates = Substitute.For<IUserDateService>();
    private readonly BulkUpdateHabitsCommandHandler _handler;

    public BulkUpdateHabitsItemsCommandTests()
    {
        _dates.GetUserTodayAsync(UserId, Arg.Any<CancellationToken>()).Returns(Today);
        _users.GetByIdAsync(UserId, Arg.Any<CancellationToken>()).Returns(User.Create("Reader", "reader@orbit.test").Value);
        _config.GetAsync(AppConfigKeys.FreeMaxHabits, AppConstants.DefaultFreeMaxHabits, Arg.Any<CancellationToken>()).Returns(5);
        _habitRepository.CountAsync(Arg.Any<Expression<Func<Habit, bool>>>(), Arg.Any<CancellationToken>()).Returns(0);
        var payGate = new PayGateService(_habitRepository, _users, _config, _dates, Substitute.For<IFeatureFlagService>());
        _unitOfWork.ExecuteInTransactionAsync(
                Arg.Any<Func<CancellationToken, Task<Result<int>>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task<Result<int>>>>(0)(call.ArgAt<CancellationToken>(1)));
        _handler = new BulkUpdateHabitsCommandHandler(_habitRepository, _dates, payGate, _unitOfWork,
            new MemoryCache(new MemoryCacheOptions()), NullLogger<BulkUpdateHabitsCommandHandler>.Instance,
            NSubstitute.Substitute.For<Orbit.Domain.Interfaces.IGenericRepository<Orbit.Domain.Entities.Tag>>(),
            NSubstitute.Substitute.For<Orbit.Domain.Interfaces.IGenericRepository<Orbit.Domain.Entities.Goal>>(),
            HabitCreationServices.OverEmptyPorts(_unitOfWork, _dates).Goals,
            NSubstitute.Substitute.For<Orbit.Domain.Interfaces.IAppConfigService>(),
            NSubstitute.Substitute.For<Orbit.Domain.Interfaces.IGenericRepository<Orbit.Domain.Entities.SentReminder>>());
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

    [Fact]
    public async Task WhenTheTransactionRetries_EachItemHasOneResultOfTheCommittedAttempt()
    {
        var habits = Habits(3);
        SetupHabits(habits);
        var attempts = 0;
        _unitOfWork.ExecuteInTransactionAsync(
                Arg.Any<Func<CancellationToken, Task<Result<int>>>>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var operation = call.ArgAt<Func<CancellationToken, Task<Result<int>>>>(0);
                var token = call.ArgAt<CancellationToken>(1);
                attempts++;
                try
                {
                    return await operation(token);
                }
                catch (InvalidOperationException) when (attempts == 1)
                {
                    return await operation(token);
                }
            });
        _unitOfWork.SaveChangesAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromException<int>(new InvalidOperationException("transient")), Task.FromResult(1));
        var items = habits.Select(habit => Rename(habit.Id, "Changed")).ToList();

        var result = await _handler.Handle(BulkUpdateHabitsCommand.ForItems(UserId, items), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        attempts.Should().Be(1);
        result.Value.AppliedCount.Should().Be(3);
        result.Value.Items!.Select(item => item.Index).Should().Equal(0, 1, 2);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task CheckArguments_RefusesAnUnknownHabitOnlyWhenRequireAllIsSet(bool requireAll, bool refused)
    {
        var habits = Habits(2);
        _habitRepository.FindAsync(Arg.Any<Expression<Func<Habit, bool>>>(),
                Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>>(), Arg.Any<CancellationToken>())
            .Returns(call => habits.Where(call.ArgAt<Expression<Func<Habit, bool>>>(0).Compile()).ToList());
        var items = habits.Select(habit => Rename(habit.Id, "Changed")).Append(Rename(Guid.NewGuid(), "Ghost")).ToList();

        var check = await BulkUpdateHabitsCommandHandler.CheckArgumentsAsync(
            BulkUpdateHabitsCommand.ForItems(UserId, items, requireAll), _habitRepository, _dates, new BulkUpdateLinkPorts(Substitute.For<IGenericRepository<Tag>>(), Substitute.For<IGenericRepository<Goal>>(), _config), CancellationToken.None);

        check.IsFailure.Should().Be(refused);
        if (refused)
            check.ErrorCode.Should().Be(ErrorMessages.HabitNotFound.Code);
    }

    [Fact]
    public async Task CheckArguments_RefusesAnInvalidItemWhenRequireAllIsSet()
    {
        var parent = Habit.Create(new HabitCreateParams(HabitSchedule.OneTime, UserId, "Parent", null, null, Today)).Value;
        var child = Habit.Create(new HabitCreateParams(HabitSchedule.OneTime, UserId, "Child", null, null, Today,
            ParentHabitId: parent.Id)).Value;
        _habitRepository.FindAsync(Arg.Any<Expression<Func<Habit, bool>>>(),
                Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>>(), Arg.Any<CancellationToken>())
            .Returns(call => new[] { parent, child }.Where(call.ArgAt<Expression<Func<Habit, bool>>>(0).Compile()).ToList());
        _habitRepository.FindAsync(Arg.Any<Expression<Func<Habit, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(call => new[] { parent, child }.Where(call.Arg<Expression<Func<Habit, bool>>>().Compile()).ToList());
        _habitRepository.FindOneTrackedAsync(Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(), Arg.Any<CancellationToken>()).Returns(parent);
        var items = new List<BulkHabitItemChanges>
        {
            new(child.Id, new BulkHabitChanges(HasIsGeneral: true, IsGeneral: true))
        };

        var refused = await BulkUpdateHabitsCommandHandler.CheckArgumentsAsync(
            BulkUpdateHabitsCommand.ForItems(UserId, items, requireAll: true), _habitRepository, _dates, new BulkUpdateLinkPorts(Substitute.For<IGenericRepository<Tag>>(), Substitute.For<IGenericRepository<Goal>>(), _config), CancellationToken.None);
        var tolerated = await BulkUpdateHabitsCommandHandler.CheckArgumentsAsync(
            BulkUpdateHabitsCommand.ForItems(UserId, items), _habitRepository, _dates, new BulkUpdateLinkPorts(Substitute.For<IGenericRepository<Tag>>(), Substitute.For<IGenericRepository<Goal>>(), _config), CancellationToken.None);

        refused.IsFailure.Should().BeTrue();
        tolerated.IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task ARevivedCompletedRootHabit_CountsAgainstTheHabitCeiling()
    {
        var finished = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, UserId, "Finished",
            FrequencyUnit.Day, 1, Today, EndDate: Today)).Value;
        finished.Log(Today).IsSuccess.Should().BeTrue();
        SetupHabits(finished);
        _habitRepository.CountAsync(Arg.Any<Expression<Func<Habit, bool>>>(), Arg.Any<CancellationToken>()).Returns(5);
        var items = new List<BulkHabitItemChanges> { new(finished.Id, new BulkHabitChanges(HasEndDate: true, EndDate: null)) };

        var result = await _handler.Handle(BulkUpdateHabitsCommand.ForItems(UserId, items), CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.ErrorCode.Should().Be(ErrorCodes.HabitLimitReached);
        await _unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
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
