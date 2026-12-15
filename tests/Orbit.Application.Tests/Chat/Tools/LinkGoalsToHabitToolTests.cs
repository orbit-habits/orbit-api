using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Domain.Entities;

namespace Orbit.Application.Tests.Chat.Tools;

public class LinkGoalsToHabitToolTests : IDisposable
{
    private readonly ChatToolPipeline _pipeline = new();
    private readonly LinkGoalsToHabitTool _tool;

    private Guid UserId => _pipeline.User.Id;

    public LinkGoalsToHabitToolTests() =>
        _tool = new LinkGoalsToHabitTool(_pipeline.Mediator, _pipeline.HabitRepository);

    public void Dispose() => _pipeline.Dispose();

    [Fact]
    public void Metadata_IsExposed()
    {
        _tool.Name.Should().Be("link_goals_to_habit");
        _tool.GetParameterSchema().Should().NotBeNull();
    }

    [Fact]
    public async Task MissingHabitId_ReturnsError()
    {
        var result = await Execute("""{"goal_ids": []}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("habit_id is required");
    }

    [Fact]
    public async Task InvalidHabitId_ReturnsError()
    {
        var result = await Execute("""{"habit_id": "x", "goal_ids": []}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("habit_id is required");
    }

    [Fact]
    public async Task MissingGoalIds_ReturnsError()
    {
        var result = await Execute($$"""{"habit_id": "{{Guid.NewGuid()}}"}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("goal_ids is required");
    }

    [Fact]
    public async Task GoalIdsNotArray_ReturnsError()
    {
        var result = await Execute($$"""{"habit_id": "{{Guid.NewGuid()}}", "goal_ids": "nope"}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("goal_ids is required");
    }

    [Fact]
    public async Task LinkGoals_ForwardsCommand_ReturnsSuccess()
    {
        var habit = HabitToolTestFactory.CreateHabit(UserId, "Run 5K");
        var goal = Goal.Create(UserId, "Race ready", 1, "goal").Value;
        _pipeline.Habits.Add(habit);
        _pipeline.Goals.Add(goal);

        var result = await Execute($$"""{"habit_id": "{{habit.Id}}", "goal_ids": ["{{goal.Id}}"]}""");

        result.Success.Should().BeTrue();
        result.EntityId.Should().Be(habit.Id.ToString());
        result.EntityName.Should().Be("Run 5K");
        habit.Goals.Should().ContainSingle().Which.Id.Should().Be(goal.Id);
    }

    [Fact]
    public async Task EmptyGoalIds_UnlinksAll_ReturnsSuccess()
    {
        var habit = HabitToolTestFactory.CreateHabit(UserId, "Run 5K");
        var goal = Goal.Create(UserId, "Race ready", 1, "goal").Value;
        habit.AddGoal(goal);
        _pipeline.Habits.Add(habit);
        _pipeline.Goals.Add(goal);

        var result = await Execute($$"""{"habit_id": "{{habit.Id}}", "goal_ids": []}""");

        result.Success.Should().BeTrue();
        habit.Goals.Should().BeEmpty();
    }

    [Fact]
    public async Task CommandFails_PropagatesError()
    {
        var habit = HabitToolTestFactory.CreateHabit(UserId, "Run 5K");
        _pipeline.Habits.Add(habit);

        var result = await Execute($$"""{"habit_id": "{{habit.Id}}", "goal_ids": ["{{Guid.NewGuid()}}"]}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Be(ErrorMessages.GoalNotFound.Message);
        result.EntityName.Should().BeNull();
    }

    [Fact]
    public async Task ForeignHabit_LookupRejectsCallerAndDoesNotExposeName()
    {
        var foreign = HabitToolTestFactory.CreateHabit(Guid.NewGuid(), "Private title");
        var goal = Goal.Create(foreign.UserId, "Private goal", 1, "goal").Value;
        foreign.AddGoal(goal);
        _pipeline.Habits.Add(foreign);
        _pipeline.Goals.Add(goal);

        var result = await Execute($$"""{"habit_id": "{{foreign.Id}}", "goal_ids": []}""");

        result.EntityName.Should().BeNull();
        result.Success.Should().BeFalse();
        foreign.Goals.Should().ContainSingle();
        await _pipeline.UnitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task MissingHabit_ReturnsNotFoundWithoutDispatch()
    {
        var id = Guid.NewGuid();
        var result = await Execute($$"""{"habit_id":"{{id}}","goal_ids":[]}""");
        result.Success.Should().BeFalse();
        result.Error.Should().Be($"Habit {id} not found.");
        await _pipeline.UnitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    private async Task<ToolResult> Execute(string json) =>
        await _tool.ExecuteAsync(JsonDocument.Parse(json).RootElement, UserId, CancellationToken.None);
}
