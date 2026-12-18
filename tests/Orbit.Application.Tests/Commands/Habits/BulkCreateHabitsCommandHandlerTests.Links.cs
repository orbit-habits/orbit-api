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
        await _goalRepo.Received(1).FindAsync(Arg.Any<Expression<Func<Goal, bool>>>(),
            Arg.Any<Func<IQueryable<Goal>, IQueryable<Goal>>?>(), Arg.Any<CancellationToken>());
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_TagIdOnARootAndOnItsChild_LinksTheTagToBoth()
    {
        var added = CaptureAddedHabits();
        var tag = OwnTags("Health").Single();

        var result = await _handler.Handle(new(UserId, [new("Root", null, FrequencyUnit.Day, 1, TagIds: [tag.Id],
            SubHabits: [new("Child", null, null, null, TagIds: [tag.Id])])]), CancellationToken.None);

        result.Value.AppliedCount.Should().Be(1);
        added.Select(habit => habit.Title).Should().Equal("Root", "Child");
        added.Should().OnlyContain(habit => habit.Tags.Single().Id == tag.Id);
    }

    public static TheoryData<string, bool, string, string> BrokenLinks() => new()
    {
        { "unknown tag", false, "TagIds", ErrorMessages.TagNotFound.Code },
        { "unknown tag", true, "SubHabits", ErrorMessages.TagNotFound.Code },
        { "unknown goal", false, "GoalIds", ErrorMessages.GoalNotFound.Code },
        { "unknown goal", true, "SubHabits", ErrorMessages.GoalNotFound.Code },
        { "too many tags", false, "Tags", ErrorMessages.MaxTagsPerHabit.Code },
        { "ambiguous tag", false, "Tags", "tag_choice_required" }
    };

    [Theory]
    [MemberData(nameof(BrokenLinks))]
    public async Task BrokenLink_FailsThePreflightAndNamesTheFieldOfTheItem(string broken, bool onChild, string field, string code)
    {
        var added = CaptureAddedHabits();
        var tags = OwnTags("Health", "Twin", "twin");
        var names = Enumerable.Range(0, AppConstants.MaxTagsPerHabit).Select(index => $"New {index}").ToList();
        var linked = broken switch
        {
            "unknown tag" => new BulkHabitItem("Linked", null, null, null, TagIds: [Guid.NewGuid()]),
            "unknown goal" => new BulkHabitItem("Linked", null, null, null, GoalIds: [Guid.NewGuid()]),
            "too many tags" => new BulkHabitItem("Linked", null, null, null, Tags: names, TagIds: [tags[0].Id]),
            _ => new BulkHabitItem("Linked", null, null, null, Tags: ["Twin"])
        };
        var item = onChild ? new BulkHabitItem("Root", null, null, null, SubHabits: [linked]) : linked;
        var command = new BulkCreateHabitsCommand(UserId, [item, new("Plain", null, null, null)]);

        var check = await BulkCreateHabitsCommandHandler.CheckArgumentsAsync(
            command, Repositories, _userDateService, _config, CancellationToken.None);
        var result = await _handler.Handle(command, CancellationToken.None);

        (check.ErrorCode ?? check.Error).Should().Be(code);
        var failed = result.Value.Results[0];
        (failed.Status, failed.Field, failed.ErrorCode ?? failed.Error).Should().Be((BulkItemStatus.Failed, field, code));
        failed.Error!.StartsWith("Sub-habit 'Linked' failed: ", StringComparison.Ordinal).Should().Be(onChild);
        added.Should().ContainSingle().Which.Title.Should().Be("Plain");
    }

    private List<Tag> OwnTags(params string[] names)
    {
        var tags = names.Select(name => Tag.Create(UserId, name, "#123456").Value).ToList();
        _tagRepo.FindTrackedAsync(Arg.Any<Expression<Func<Tag, bool>>>(), Arg.Any<CancellationToken>()).Returns(tags.AsReadOnly());
        _tagRepo.FindAsync(Arg.Any<Expression<Func<Tag, bool>>>(), Arg.Any<CancellationToken>()).Returns(tags.AsReadOnly());
        return tags;
    }
}
