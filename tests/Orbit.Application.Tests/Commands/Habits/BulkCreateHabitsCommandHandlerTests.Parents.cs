using System.Linq.Expressions;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Common;
using Orbit.Application.Habits.Commands;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.ValueObjects;

namespace Orbit.Application.Tests.Commands.Habits;

public partial class BulkCreateHabitsCommandHandlerTests
{
    private void ExistingHabits(params Habit[] habits) =>
        _habitRepo.FindTrackedAsync(Arg.Any<Expression<Func<Habit, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(habits.ToList().AsReadOnly());

    private static Habit Existing(string title, Guid? parentId = null, int? position = null) =>
        Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, UserId, title, FrequencyUnit.Day, 1, Today,
            ParentHabitId: parentId, Position: position)).Value;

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

        var result = await _handler.Handle(new(UserId, items), CancellationToken.None);

        result.Value.AppliedCount.Should().Be(2);
        added.Select(habit => (habit.Title, habit.ParentHabitId, habit.Position)).Should().BeEquivalentTo(
        [
            ("First", (Guid?)parent.Id, (int?)4), ("Second", (Guid?)parent.Id, (int?)5), ("Leaf", (Guid?)added[1].Id, (int?)0)
        ]);
        added.Single(habit => habit.Title == "First").NextDueDate.Should().Be(Today);
        await _payGate.DidNotReceive().CanCreateHabits(Arg.Any<Guid>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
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

    [Fact]
    public async Task Handle_NewParentPlacement_CreatesARootAndTakesARootSlot()
    {
        var added = CaptureAddedHabits();
        var parent = Existing("Parent");
        ExistingHabits(parent);

        await _handler.Handle(new(UserId,
            [new("Own root", null, FrequencyUnit.Day, 1, ParentHabitId: parent.Id, Placement: HabitPlacement.NewParent)]),
            CancellationToken.None);

        added.Should().ContainSingle().Which.ParentHabitId.Should().BeNull();
        await _payGate.Received(1).CanCreateHabits(UserId, 1, Arg.Any<CancellationToken>());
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
