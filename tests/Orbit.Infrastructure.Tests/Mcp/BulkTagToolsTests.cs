using System.Security.Claims;
using FluentAssertions;
using NSubstitute;
using Orbit.Api.Mcp;
using Orbit.Api.Mcp.Tools;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Infrastructure.Tests.Mcp;

public class BulkTagToolsTests
{
    private readonly IAgentOperationExecutor _executor = Substitute.For<IAgentOperationExecutor>();
    private readonly ClaimsPrincipal _user = new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString())], "Test"));

    private TagTools Tools()
    {
        _executor.ExecuteAsync(Arg.Any<AgentExecuteOperationRequest>(), Arg.Any<CancellationToken>())
            .Returns(new AgentExecuteOperationResponse(new AgentOperationResult("op", "op", AgentRiskClass.Low,
                AgentConfirmationRequirement.None, AgentOperationStatus.Succeeded)));
        return new TagTools(null!, new McpExecutorBridge(_executor));
    }

    [Fact]
    public async Task ItemsJson_GoesToTheExecutorAsOneOperationWithTheWholeArray()
    {
        var items = """[{"name":"A","color":"#112233"},{"name":"B","color":"#445566"}]""";

        var result = await Tools().CreateTag(_user, itemsJson: items);

        result.IsError.Should().NotBe(true);
        var request = (AgentExecuteOperationRequest)_executor.ReceivedCalls().Single().GetArguments()[0]!;
        request.OperationId.Should().Be("create_tag");
        request.Arguments.GetProperty("items").GetArrayLength().Should().Be(2);
    }

    [Fact]
    public async Task ItemsJson_ThatIsNotAnArray_IsRefusedBeforeTheExecutor()
    {
        var result = await Tools().DeleteTag(_user, itemsJson: """{"tag_id":"x"}""");

        result.IsError.Should().BeTrue();
        _executor.ReceivedCalls().Should().BeEmpty();
    }
}
