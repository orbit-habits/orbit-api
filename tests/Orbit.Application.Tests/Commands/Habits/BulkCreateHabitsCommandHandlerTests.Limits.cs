using System.Linq.Expressions;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Common;
using Orbit.Application.Habits.Commands;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;

namespace Orbit.Application.Tests.Commands.Habits;

public partial class BulkCreateHabitsCommandHandlerTests
{
    [Fact]
    public async Task Handle_EightyHabitsWithATagIdAndOneChildEach_IsOneCommandOneTagQueryAndOneSave()
    {
        var added = CaptureAddedHabits();
        var tag = Tag.Create(UserId, "Health", "#112233").Value;
        _tagRepo.FindTrackedAsync(Arg.Any<Expression<Func<Tag, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(new List<Tag> { tag }.AsReadOnly());
        var items = Enumerable.Range(0, 80).Select(index => new BulkHabitItem($"Habit {index}", null, FrequencyUnit.Day, 1,
            TagIds: [tag.Id], SubHabits: [new($"Step {index}", null, null, null, TagIds: [tag.Id])])).ToList();

        var result = await _handler.Handle(new(UserId, items), CancellationToken.None);

        result.IsSuccess.Should().BeTrue(result.Error);
        result.Value.AppliedCount.Should().Be(80);
        added.Should().HaveCount(160).And.OnlyContain(habit => habit.Tags.Contains(tag));
        await _unitOfWork.Received(1).ExecuteInTransactionAsync(
            Arg.Any<Func<CancellationToken, Task<Result<BulkCreateResult>>>>(), Arg.Any<CancellationToken>());
        await _tagRepo.Received(1).FindTrackedAsync(Arg.Any<Expression<Func<Tag, bool>>>(), Arg.Any<CancellationToken>());
        await _habitRepo.Received(1).FindAsync(Arg.Any<Expression<Func<Habit, bool>>>(), Arg.Any<CancellationToken>());
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_HundredAndOneRoots_AreRefusedWholeWithNothingWritten()
    {
        var items = Enumerable.Range(0, 101).Select(index => new BulkHabitItem($"Habit {index}", null, FrequencyUnit.Day, 1)).ToList();

        var result = await _handler.Handle(new(UserId, items), CancellationToken.None);

        result.ErrorCode.Should().Be(ValidationErrorCodes.BulkCreateLimit);
        await _habitRepo.DidNotReceive().AddAsync(Arg.Any<Habit>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_MoreNodesThanTheNodeLimit_IsRefusedWholeWithTheNodeLimitCode()
    {
        var roots = Enumerable.Range(0, 26).Select(_ => new BulkHabitItem("Root", null, FrequencyUnit.Day, 1,
            SubHabits: Enumerable.Range(0, 20).Select(_ => new BulkHabitItem("Child", null, null, null)).ToList())).ToList();

        var result = await _handler.Handle(new(UserId, roots), CancellationToken.None);

        result.ErrorCode.Should().Be(ValidationErrorCodes.BulkCreateNodeLimit);
        await _habitRepo.DidNotReceive().AddAsync(Arg.Any<Habit>(), Arg.Any<CancellationToken>());
    }
}
