using System.Text.Json;
using FluentAssertions;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Domain.Entities;

namespace Orbit.Application.Tests.Chat.Tools;

public sealed class DeleteGoalToolTests : IDisposable
{
    private readonly ChatToolPipeline _pipeline = new();

    public void Dispose() => _pipeline.Dispose();

    [Fact]
    public async Task ExecuteAsync_SoftDeletesGoalThroughDeleteGoalCommand()
    {
        var goal = Goal.Create(_pipeline.User.Id, "Books", 20m, "books").Value;
        _pipeline.Goals.Add(goal);
        var result = await new DeleteGoalTool(_pipeline.Mediator).ExecuteAsync(Args(goal.Id), _pipeline.User.Id, default);
        result.Success.Should().BeTrue();
        result.EntityId.Should().Be(goal.Id.ToString());
        goal.IsDeleted.Should().BeTrue();
    }

    [Fact]
    public async Task ExecuteAsync_CommandReturnsGoalNotFound_ReturnsNotFoundResult()
    {
        var foreign = Goal.Create(Guid.NewGuid(), "Foreign", 20m, "books").Value;
        _pipeline.Goals.Add(foreign);
        var result = await new DeleteGoalTool(_pipeline.Mediator).ExecuteAsync(Args(foreign.Id), _pipeline.User.Id, default);
        result.Success.Should().BeFalse();
        result.Error.Should().Be($"Goal {foreign.Id} not found.");
        foreign.IsDeleted.Should().BeFalse();
    }

    private static JsonElement Args(Guid goalId) => JsonSerializer.SerializeToElement(new { goal_id = goalId });
}
