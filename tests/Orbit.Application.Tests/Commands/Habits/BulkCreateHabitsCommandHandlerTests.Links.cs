using System.Linq.Expressions;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Application.Habits.Commands;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.ValueObjects;

namespace Orbit.Application.Tests.Commands.Habits;

public partial class BulkCreateHabitsCommandHandlerTests
{
    private List<Habit> CaptureAddedHabits()
    {
        var added = new List<Habit>();
        _habitRepo.AddAsync(Arg.Do<Habit>(added.Add), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        return added;
    }

    [Fact]
    public async Task Handle_TagIdOrGoalIdThatTheUserDoesNotOwn_FailsOnlyThatItem()
    {
        var added = CaptureAddedHabits();
        _goalRepo.FindTrackedAsync(Arg.Any<Expression<Func<Goal, bool>>>(),
            Arg.Any<Func<IQueryable<Goal>, IQueryable<Goal>>>(), Arg.Any<CancellationToken>()).Returns(new List<Goal>().AsReadOnly());
        var items = new List<BulkHabitItem>
        {
            new("Foreign tag", null, FrequencyUnit.Day, 1, TagIds: [Guid.NewGuid()]),
            new("Foreign goal", null, FrequencyUnit.Day, 1, GoalIds: [Guid.NewGuid()]),
            new("Plain", null, FrequencyUnit.Day, 1)
        };

        var result = await _handler.Handle(new(UserId, items), CancellationToken.None);

        result.Value.Results.Select(item => (item.Status, item.Field, item.ErrorCode)).Should().Equal(
            (BulkItemStatus.Failed, "TagIds", ErrorMessages.TagNotFound.Code),
            (BulkItemStatus.Failed, "GoalIds", ErrorMessages.GoalNotFound.Code), (BulkItemStatus.Success, null, null));
        added.Should().ContainSingle().Which.Title.Should().Be("Plain");
    }

    [Fact]
    public async Task Handle_GoalIds_LinkEveryGoalAndSyncOnceInsteadOfSavingTwice()
    {
        CaptureAddedHabits();
        var goal = Goal.Create(UserId, "Run", 5, "km").Value;
        _goalRepo.FindTrackedAsync(Arg.Any<Expression<Func<Goal, bool>>>(),
                Arg.Any<Func<IQueryable<Goal>, IQueryable<Goal>>>(), Arg.Any<CancellationToken>())
            .Returns(new List<Goal> { goal }.AsReadOnly());
        var items = Enumerable.Range(0, 3).Select(index => new BulkHabitItem($"Run {index}", null, FrequencyUnit.Day, 1,
            GoalIds: [goal.Id])).ToList();

        var result = await _handler.Handle(new(UserId, items), CancellationToken.None);

        result.Value.AppliedCount.Should().Be(3);
        goal.Habits.Should().HaveCount(3);
        await _goalRepo.Received(1).FindTrackedAsync(Arg.Any<Expression<Func<Goal, bool>>>(),
            Arg.Any<Func<IQueryable<Goal>, IQueryable<Goal>>>(), Arg.Any<CancellationToken>());
        await _goalCompletion.Received(1).SyncDerivedGoalsAsync(UserId,
            Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Single() == goal.Id), Today, false, Arg.Any<CancellationToken>(), null);
        await _unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }
}
