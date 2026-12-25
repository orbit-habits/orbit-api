using System.Text.Json;
using FluentAssertions;
using Orbit.Domain.Entities;
using Orbit.Domain.Models;

namespace Orbit.Domain.Tests.Entities;

public class AiPlanTests
{
    [Theory]
    [InlineData("done", true)]
    [InlineData("failed", true)]
    [InlineData("skipped", true)]
    [InlineData("unknown", false)]
    public void Recording_RejectsInvalidPlanStatus(string status, bool valid)
    {
        var plan = new AiPlan(Guid.NewGuid(), "Your progress", [new("1", "Read habits", status, "query_habits", "execution"),
            new("2", "Read goals", "done", "query_goals", "execution")]);
        var response = JsonSerializer.Serialize(new { plan }, AiPlan.JsonOptions);
        var recorded = ConversationTurn.Create(Guid.NewGuid(), Guid.NewGuid(), "assistant", DateTime.UtcNow, null, null, "[]", response);
        recorded.IsSuccess.Should().Be(valid);
    }
}
