using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Domain.Entities;

namespace Orbit.Application.Tests.Chat.Tools;

public class MoveHabitParentToolTests : IDisposable
{
    private readonly ChatToolPipeline _pipeline = new();
    private readonly Habit _habit;
    private readonly MoveHabitParentTool _tool;
    private Guid UserId => _pipeline.User.Id;

    public MoveHabitParentToolTests()
    {
        _habit = HabitToolTestFactory.CreateHabit(UserId, "Floss");
        _pipeline.Habits.Add(_habit);
        _tool = new MoveHabitParentTool(_pipeline.Mediator, _pipeline.HabitRepository);
    }

    public void Dispose() => _pipeline.Dispose();

    [Fact]
    public void Metadata_IsExposed()
    {
        _tool.Name.Should().Be("move_habit_parent");
        _tool.GetParameterSchema().Should().NotBeNull();
    }

    [Fact]
    public async Task MissingHabitId_ReturnsError()
    {
        var result = await Execute("{}");

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("habit_id is required");
    }

    [Fact]
    public async Task InvalidHabitId_ReturnsError()
    {
        var result = await Execute("""{"habit_id": "not-a-guid"}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("habit_id is required");
    }

    [Fact]
    public async Task InvalidParentId_ReturnsError()
    {
        var result = await Execute($$"""{"habit_id": "{{_habit.Id}}", "parent_id": "nope"}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("parent_id must be a valid GUID");
        _habit.ParentHabitId.Should().BeNull();
        await _pipeline.UnitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PromoteToTopLevel_SendsNullParent_ReturnsSuccess()
    {
        var parent = HabitToolTestFactory.CreateHabit(UserId, "Evening");
        _pipeline.Habits.Add(parent);
        _habit.SetParentHabitId(parent.Id);

        var result = await Execute($$"""{"habit_id": "{{_habit.Id}}"}""");

        result.Success.Should().BeTrue();
        result.EntityId.Should().Be(_habit.Id.ToString());
        result.EntityName.Should().Be("Floss");
        _habit.ParentHabitId.Should().BeNull();
        await _pipeline.UnitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Reparent_ForwardsParentId()
    {
        var parent = HabitToolTestFactory.CreateHabit(UserId, "Evening");
        _pipeline.Habits.Add(parent);

        var result = await Execute($$"""{"habit_id": "{{_habit.Id}}", "parent_id": "{{parent.Id}}"}""");

        result.Success.Should().BeTrue();
        _habit.ParentHabitId.Should().Be(parent.Id);
        await _pipeline.UnitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CommandFails_PropagatesError()
    {
        var child = HabitToolTestFactory.CreateHabit(UserId, "Child");
        child.SetParentHabitId(_habit.Id);
        _pipeline.Habits.Add(child);

        var result = await Execute($$"""{"habit_id": "{{_habit.Id}}", "parent_id": "{{child.Id}}"}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Be(ErrorMessages.CircularReference.Message);
        result.EntityName.Should().BeNull();
        _habit.ParentHabitId.Should().BeNull();
    }

    [Fact]
    public async Task MissingHabit_ReturnsNotFoundWithoutDispatch()
    {
        var id = Guid.NewGuid();
        var result = await Execute($$"""{"habit_id":"{{id}}"}""");
        result.Success.Should().BeFalse();
        result.Error.Should().Be($"Habit {id} not found.");
        await _pipeline.UnitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ForeignHabit_LookupRejectsCallerAndDoesNotDispatch()
    {
        var foreign = HabitToolTestFactory.CreateHabit(Guid.NewGuid(), "Private title");
        foreign.SetParentHabitId(Guid.NewGuid());
        _pipeline.Habits.Add(foreign);
        var result = await Execute($$"""{"habit_id":"{{foreign.Id}}"}""");
        result.Success.Should().BeFalse();
        result.EntityName.Should().BeNull();
        result.Error.Should().Be($"Habit {foreign.Id} not found.");
        foreign.ParentHabitId.Should().NotBeNull();
        await _pipeline.UnitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    private async Task<ToolResult> Execute(string json) =>
        await _tool.ExecuteAsync(JsonDocument.Parse(json).RootElement, UserId, CancellationToken.None);
}
