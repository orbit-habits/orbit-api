using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;

namespace Orbit.Application.Tests.Chat.Tools;

public class LinkHabitsToGoalToolTests : IDisposable
{
    private readonly ChatToolPipeline _pipeline = new();
    private readonly LinkHabitsToGoalTool _tool;

    private Guid UserId => _pipeline.User.Id;
    private static readonly DateOnly Today = new(2026, 4, 3);

    public LinkHabitsToGoalToolTests() =>
        _tool = new LinkHabitsToGoalTool(_pipeline.Mediator, _pipeline.GoalRepository);

    public void Dispose() => _pipeline.Dispose();

    [Fact]
    public async Task LinkHabits_ReturnsSuccessAndSaves()
    {
        var goal = Goal.Create(UserId, "Be Healthy", 1, "goal").Value;
        var habit = CreateHabit("Run");
        _pipeline.Goals.Add(goal);
        _pipeline.Habits.Add(habit);

        var result = await Execute($$$"""{"goal_id": "{{{goal.Id}}}", "habit_ids": ["{{{habit.Id}}}"]}""");

        result.Success.Should().BeTrue();
        result.EntityName.Should().Be("Be Healthy");
        goal.Habits.Should().ContainSingle().Which.Id.Should().Be(habit.Id);
        await _pipeline.UnitOfWork.Received().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GoalNotFound_ReturnsError()
    {
        var goalId = Guid.NewGuid();
        var habitId = Guid.NewGuid();
        var result = await Execute($$$"""{"goal_id": "{{{goalId}}}", "habit_ids": ["{{{habitId}}}"]}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Be(ErrorMessages.GoalNotFound.Message);
    }

    [Fact]
    public async Task HabitNotFound_ReturnsCommandFailure()
    {
        var goal = Goal.Create(UserId, "Be Healthy", 1, "goal").Value;
        _pipeline.Goals.Add(goal);

        var missingId = Guid.NewGuid();
        var result = await Execute($$$"""{"goal_id": "{{{goal.Id}}}", "habit_ids": ["{{{missingId}}}"]}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Be(ErrorMessages.HabitNotFound.Message);
    }

    [Fact]
    public async Task MissingGoalId_ReturnsError()
    {
        var habitId = Guid.NewGuid();
        var result = await Execute($$$"""{"habit_ids": ["{{{habitId}}}"]}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("goal_id is required");
    }

    [Fact]
    public async Task MissingHabitIds_ReturnsError()
    {
        var goalId = Guid.NewGuid();
        var result = await Execute($$$"""{"goal_id": "{{{goalId}}}"}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("habit_ids is required");
    }

    [Fact]
    public async Task TooManyHabits_ReturnsError()
    {
        var goalId = Guid.NewGuid();
        var ids = Enumerable.Range(0, AppConstants.MaxHabitsPerGoal + 1)
            .Select(_ => $"\"{Guid.NewGuid()}\"");
        var idsJson = string.Join(",", ids);

        var result = await Execute($$$"""{"goal_id": "{{{goalId}}}", "habit_ids": [{{{idsJson}}}]}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("at most");
    }

    [Fact]
    public async Task ReplacesExistingLinks()
    {
        var goal = Goal.Create(UserId, "Be Healthy", 1, "goal").Value;
        var oldHabit = CreateHabit("Walk");
        goal.AddHabit(oldHabit);
        var newHabit = CreateHabit("Run");
        _pipeline.Goals.Add(goal);
        _pipeline.Habits.AddRange([oldHabit, newHabit]);

        var result = await Execute($$$"""{"goal_id": "{{{goal.Id}}}", "habit_ids": ["{{{newHabit.Id}}}"]}""");

        result.Success.Should().BeTrue();
        goal.Habits.Select(habit => habit.Id).Should().Equal(newHabit.Id);
    }

    private Habit CreateHabit(string title) =>
        Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, UserId, title, FrequencyUnit.Day, 1, DueDate: Today)).Value;

    private async Task<ToolResult> Execute(string json) =>
        await _tool.ExecuteAsync(JsonDocument.Parse(json).RootElement, UserId, CancellationToken.None);
}
