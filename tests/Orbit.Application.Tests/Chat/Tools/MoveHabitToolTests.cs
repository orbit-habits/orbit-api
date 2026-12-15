using System.Linq.Expressions;
using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;

namespace Orbit.Application.Tests.Chat.Tools;

public class MoveHabitToolTests : IDisposable
{
    private readonly ChatToolPipeline _pipeline = new();
    private readonly MoveHabitTool _tool;
    private Guid UserId => _pipeline.User.Id;
    private static readonly DateOnly Today = new(2026, 4, 3);

    public MoveHabitToolTests() => _tool = new MoveHabitTool(_pipeline.Mediator, _pipeline.HabitRepository);

    public void Dispose() => _pipeline.Dispose();

    [Fact]
    public async Task MoveUnderParent_RoutesToGuardedCommand()
    {
        var child = CreateHabit("Floss");
        var parent = CreateHabit("Before Bed");
        _pipeline.Habits.AddRange([child, parent]);

        var result = await Execute($$$"""{"habit_id": "{{{child.Id}}}", "new_parent_id": "{{{parent.Id}}}"}""");

        result.Success.Should().BeTrue();
        result.EntityName.Should().Be("Floss");
        child.ParentHabitId.Should().Be(parent.Id);
        await _pipeline.UnitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PromoteToTopLevel_RoutesToGuardedCommand()
    {
        var child = CreateHabit("Floss");
        child.SetParentHabitId(Guid.NewGuid());
        _pipeline.Habits.Add(child);

        var result = await Execute($$$"""{"habit_id": "{{{child.Id}}}"}""");

        result.Success.Should().BeTrue();
        child.ParentHabitId.Should().BeNull();
        await _pipeline.UnitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HabitNotFound_ReturnsError()
    {
        var id = Guid.NewGuid();

        var result = await Execute($$$"""{"habit_id": "{{{id}}}"}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Be(ErrorMessages.HabitNotFound.Message);
    }

    [Fact]
    public async Task ParentNotFound_ReturnsError()
    {
        var child = CreateHabit("Floss");
        _pipeline.Habits.Add(child);
        var missingParentId = Guid.NewGuid();

        var result = await Execute($$$"""{"habit_id": "{{{child.Id}}}", "new_parent_id": "{{{missingParentId}}}"}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Be(ErrorMessages.TargetParentNotFound.Message);
        child.ParentHabitId.Should().BeNull();
    }

    [Fact]
    public async Task SelfReference_ReturnsError()
    {
        var habit = CreateHabit("Water");
        _pipeline.Habits.Add(habit);

        var result = await Execute($$$"""{"habit_id": "{{{habit.Id}}}", "new_parent_id": "{{{habit.Id}}}"}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Be(ErrorMessages.SelfParent.Message);
    }

    [Fact]
    public async Task MissingHabitId_ReturnsError()
    {
        var result = await Execute("{}");

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("habit_id is required");
    }

    [Fact]
    public async Task WrongUser_CommandFailurePreventsDisplayLookup()
    {
        var child = CreateHabit("Owner child");
        child.SetParentHabitId(Guid.NewGuid());
        _pipeline.Habits.Add(child);
        var attackerId = Guid.NewGuid();

        var attackerResult = await _tool.ExecuteAsync(
            PromoteArgs(child.Id), attackerId, CancellationToken.None);

        attackerResult.Success.Should().BeFalse();
        attackerResult.Error.Should().Be(ErrorMessages.HabitNotFound.Message);
        child.ParentHabitId.Should().NotBeNull();
        await _pipeline.HabitRepository.DidNotReceive().FindAsync(
            Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PromoteAtCeiling_ReturnsNeutralFailureWithoutMutatingChild()
    {
        var root = CreateHabit("Existing");
        var child = CreateHabit("Floss");
        child.SetParentHabitId(root.Id);
        _pipeline.Habits.AddRange([root, child]);
        _pipeline.AppConfig.GetAsync(AppConfigKeys.FreeMaxHabits, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(1);

        var result = await Execute($$$"""{"habit_id": "{{{child.Id}}}"}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Be("You've reached the 1 habit limit.");
        result.ErrorCode.Should().Be(ErrorCodes.HabitLimitReached);
        child.ParentHabitId.Should().Be(root.Id);
    }

    private static JsonElement PromoteArgs(Guid habitId) =>
        JsonDocument.Parse($$"""{"habit_id":"{{habitId}}"}""").RootElement;

    private Habit CreateHabit(string title) =>
        Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, UserId, title, FrequencyUnit.Day, 1, DueDate: Today)).Value;

    private async Task<ToolResult> Execute(string json) =>
        await _tool.ExecuteAsync(JsonDocument.Parse(json).RootElement, UserId, CancellationToken.None);
}
