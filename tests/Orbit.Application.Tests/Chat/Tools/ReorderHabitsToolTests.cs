using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;

namespace Orbit.Application.Tests.Chat.Tools;

public class ReorderHabitsToolTests : IDisposable
{
    private readonly ChatToolPipeline _pipeline = new();
    private readonly ReorderHabitsTool _tool;
    private Guid UserId => _pipeline.User.Id;

    public ReorderHabitsToolTests() => _tool = new ReorderHabitsTool(_pipeline.Mediator);

    public void Dispose() => _pipeline.Dispose();

    [Fact]
    public void Metadata_IsExposed()
    {
        _tool.Name.Should().Be("reorder_habits");
        _tool.GetParameterSchema().Should().NotBeNull();
    }

    [Fact]
    public async Task MissingPositions_ReturnsError()
    {
        var result = await Execute("{}");

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("positions is required");
    }

    [Fact]
    public async Task PositionsNotArray_ReturnsError()
    {
        var result = await Execute("""{"positions": 3}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("positions is required");
    }

    [Fact]
    public async Task ItemMissingPosition_ReturnsError()
    {
        var result = await Execute($$"""{"positions": [{"habit_id": "{{Guid.NewGuid()}}"}]}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("valid habit_id GUID and an integer position");
    }

    [Fact]
    public async Task ItemWithInvalidGuid_ReturnsError()
    {
        var result = await Execute("""{"positions": [{"habit_id": "bad", "position": 0}]}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("valid habit_id GUID");
    }

    [Fact]
    public async Task ValidPositions_ForwardsCommand_ReturnsSuccess()
    {
        var first = HabitToolTestFactory.CreateHabit(UserId, "First");
        var second = HabitToolTestFactory.CreateHabit(UserId, "Second");
        _pipeline.Habits.AddRange([first, second]);

        var result = await Execute(
            $$"""{"positions": [{"habit_id": "{{first.Id}}", "position": 1}, {"habit_id": "{{second.Id}}", "position": 0}]}""");

        result.Success.Should().BeTrue();
        result.EntityName.Should().Be("2 habits");
        second.Position.Should().Be(0);
        first.Position.Should().Be(1);
        await _pipeline.UnitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CommandFails_PropagatesError()
    {
        var foreign = HabitToolTestFactory.CreateHabit(Guid.NewGuid(), "Foreign");
        _pipeline.Habits.Add(foreign);

        var result = await Execute($$"""{"positions": [{"habit_id": "{{foreign.Id}}", "position": 0}]}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Be(ErrorMessages.HabitNotFound.Message);
        await _pipeline.UnitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    private async Task<ToolResult> Execute(string json) =>
        await _tool.ExecuteAsync(JsonDocument.Parse(json).RootElement, UserId, CancellationToken.None);
}
