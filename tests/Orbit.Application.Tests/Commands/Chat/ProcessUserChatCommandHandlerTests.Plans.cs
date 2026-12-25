using System.Text.Json;
using FluentAssertions;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Models;
using Orbit.Application.Common;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

public partial class ProcessUserChatCommandHandlerTests
{
    [Fact]
    public void Plan_OldClientIgnoresBlockAndAcceptsOldPayload()
    {
        var plan = new AiPlan(Guid.NewGuid(), "Your progress", [new("1", "Read habits", "done", "read_one", "execution"),
            new("2", "Read goals", "done", "read_two", "execution")]);
        var response = new ChatResponse("Done", [], Plan: plan);
        var payload = JsonSerializer.Serialize(response, AiPlan.JsonOptions);
        var client = JsonSerializer.Deserialize<OldPlanClientResponse>(payload, AiPlan.JsonOptions);
        client!.AiMessage.Should().Be("Done");
        JsonSerializer.Deserialize<ChatResponse>("{\"aiMessage\":\"Done\",\"actions\":[]}", AiPlan.JsonOptions)!.Plan.Should().BeNull();
        JsonSerializer.Deserialize<OldPlanClientEvent>(new ChatStreamEvent("plan", Plan: plan).ToJson(), AiPlan.JsonOptions)!.Type.Should().Be("plan");
    }

    private sealed record OldPlanClientResponse(string? AiMessage);
    private sealed record OldPlanClientEvent(string Type);
}
