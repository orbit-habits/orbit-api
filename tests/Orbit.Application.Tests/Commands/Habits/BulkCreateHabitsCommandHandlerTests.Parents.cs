using System.Linq.Expressions;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Orbit.Application.Common;
using Orbit.Application.Habits.Commands;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.ValueObjects;

namespace Orbit.Application.Tests.Commands.Habits;

public partial class BulkCreateHabitsCommandHandlerTests
{
    private void ExistingHabits(params Habit[] habits)
    {
        _habitRepo.FindTrackedAsync(Arg.Any<Expression<Func<Habit, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(call => habits.Where(call.Arg<Expression<Func<Habit, bool>>>().Compile()).ToList());
        _habitRepo.FindAsync(Arg.Any<Expression<Func<Habit, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(call => habits.Where(call.Arg<Expression<Func<Habit, bool>>>().Compile()).ToList());
    }

    private static Habit Existing(string title, Guid? parentId = null, int? position = null) =>
        Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, UserId, title, FrequencyUnit.Day, 1, Today,
            ParentHabitId: parentId, Position: position)).Value;

    /// <summary>The handler with the real plan gate, for a free account that already holds every top-level habit of its plan.</summary>
    private BulkCreateHabitsCommandHandler HandlerAtTheFreeLimit()
    {
        var users = Substitute.For<IGenericRepository<User>>();
        users.GetByIdAsync(UserId, Arg.Any<CancellationToken>()).Returns(User.Create("Free", "free@example.test").Value);
        _habitRepo.CountAsync(Arg.Any<Expression<Func<Habit, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(AppConstants.DefaultFreeMaxHabits);
        var gate = new PayGateService(_habitRepo, users, _config, _userDateService, Substitute.For<IFeatureFlagService>());
        var services = HabitCreationServices.OverEmptyPorts(_unitOfWork, _userDateService, _goalRepo);
        return new BulkCreateHabitsCommandHandler(Repositories, gate, _userDateService, _unitOfWork, _cache, _config,
            services.Goals, services.Gamification, NullLogger<BulkCreateHabitsCommandHandler>.Instance);
    }

    [Fact]
    public async Task Handle_ExistingParent_AddsChildrenAfterTheLastSiblingWithoutTakingARootSlot()
    {
        var added = CaptureAddedHabits();
        var parent = Existing("Parent");
        ExistingHabits(parent, Existing("Old child", parent.Id, 3));
        var items = new List<BulkHabitItem>
        {
            new("First", null, null, null, ParentHabitId: parent.Id),
            new("Second", null, null, null, ParentHabitId: parent.Id, SubHabits: [new("Leaf", null, null, null)])
        };

        var result = await HandlerAtTheFreeLimit().Handle(new(UserId, items), CancellationToken.None);

        result.Value.AppliedCount.Should().Be(2);
        added.Select(habit => (habit.Title, habit.ParentHabitId, habit.Position)).Should().BeEquivalentTo(
        [
            ("First", (Guid?)parent.Id, (int?)4), ("Second", (Guid?)parent.Id, (int?)5), ("Leaf", (Guid?)added[1].Id, (int?)0)
        ]);
        added.Single(habit => habit.Title == "First").NextDueDate.Should().Be(Today);
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_ChecklistItemPlacement_AppendsToTheParentAndCreatesNoHabit()
    {
        var added = CaptureAddedHabits();
        var parent = Existing("Parent");
        ExistingHabits(parent);

        var result = await _handler.Handle(new(UserId,
            [new("Pack the bag", null, null, null, ParentHabitId: parent.Id, Placement: HabitPlacement.ChecklistItem)]),
            CancellationToken.None);

        result.Value.Results.Single().Should().Match<BulkCreateItemResult>(item =>
            item.Status == BulkItemStatus.Success && item.HabitId == parent.Id);
        parent.ChecklistItems.Select(item => item.Text).Should().Equal("Pack the bag");
        added.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Handle_NewParentPlacement_CreatesARootAndTakesARootSlot(bool atTheLimit)
    {
        var added = CaptureAddedHabits();
        var parent = Existing("Parent");
        ExistingHabits(parent);

        var result = await (atTheLimit ? HandlerAtTheFreeLimit() : _handler).Handle(new(UserId,
            [new("Own root", null, FrequencyUnit.Day, 1, ParentHabitId: parent.Id, Placement: HabitPlacement.NewParent)]),
            CancellationToken.None);

        result.ErrorCode.Should().Be(atTheLimit ? ErrorMessages.HabitLimitReached.Code : null);
        added.Select(habit => (habit.Title, habit.ParentHabitId)).Should().Equal(
            atTheLimit ? [] : [("Own root", (Guid?)null)]);
    }

    [Fact]
    public async Task Handle_ChildWithNoDateUnderAnOverdueParent_StartsToday()
    {
        var added = CaptureAddedHabits();
        var parent = Habit.Create(new HabitCreateParams(
            HabitSchedule.Recurring, UserId, "Overdue", FrequencyUnit.Day, 1, Today.AddDays(-9))).Value;
        ExistingHabits(parent);

        await _handler.Handle(new(UserId, [new("Child", null, null, null, ParentHabitId: parent.Id)]), CancellationToken.None);

        added.Should().ContainSingle().Which.NextDueDate.Should().Be(Today);
    }

    [Fact]
    public async Task Handle_ChecklistItemsPastTheLimitOfTheParent_FailOnlyTheItemThatDoesNotFit()
    {
        CaptureAddedHabits();
        var parent = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, UserId, "Parent", FrequencyUnit.Day, 1, Today,
            ChecklistItems: [.. Enumerable.Range(1, DomainConstants.MaxChecklistItems - 1)
                .Select(index => new ChecklistItem($"Item {index}", false))])).Value;
        ExistingHabits(parent);

        var result = await _handler.Handle(new(UserId,
            [.. new[] { "Fits", "Too many" }.Select(title =>
                new BulkHabitItem(title, null, null, null, ParentHabitId: parent.Id, Placement: HabitPlacement.ChecklistItem))]),
            CancellationToken.None);

        result.Value.Results.Select(item => (item.Status, item.ErrorCode)).Should().Equal(
            (BulkItemStatus.Success, null), (BulkItemStatus.Failed, DomainErrors.ChecklistFull.Code));
        parent.ChecklistItems.Should().HaveCount(DomainConstants.MaxChecklistItems);
        parent.ChecklistItems[^1].Text.Should().Be("Fits");
    }

    [Fact]
    public async Task Handle_ParentOutsideTheAccountPlacementWithoutParentAndDeepParent_FailOnlyTheirItems()
    {
        var added = CaptureAddedHabits();
        var chain = new List<Habit> { Existing("Level 0") };
        for (var level = 1; level < AppConstants.MaxHabitDepth; level++)
            chain.Add(Existing($"Level {level}", chain[^1].Id, 0));
        var (middle, leaf) = (chain[1], chain[^1]);
        ExistingHabits([.. chain]);
        var items = new List<BulkHabitItem>
        {
            new("Foreign parent", null, null, null, ParentHabitId: Guid.NewGuid()),
            new("No parent", null, FrequencyUnit.Day, 1, Placement: HabitPlacement.SubHabit),
            new("Too deep", null, null, null, ParentHabitId: leaf.Id),
            new("Fits", null, null, null, ParentHabitId: middle.Id)
        };

        var result = await _handler.Handle(new(UserId, items), CancellationToken.None);

        result.Value.Results.Select(item => item.ErrorCode).Should().Equal(
            ErrorMessages.ParentHabitNotFound.Code, null, ErrorMessages.MaxDepthReached.Code, null);
        result.Value.Results[1].Error.Should().Be("invalid_placement");
        added.Should().ContainSingle().Which.Title.Should().Be("Fits");
    }
}
