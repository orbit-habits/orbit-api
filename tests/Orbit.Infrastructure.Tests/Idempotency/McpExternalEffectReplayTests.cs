using System.Text.Json;
using FluentAssertions;
using MediatR;
using Orbit.Infrastructure.Tests.Controllers;
using NSubstitute;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Services;

namespace Orbit.Infrastructure.Tests.Idempotency;

public class McpExternalEffectReplayTests
{
    public static TheoryData<string, string, bool> Calls => new()
    {
        { "manage_subscription", """{"action":"create_checkout","interval":"monthly"}""", true },
        { "manage_subscription", """{"action":"create_portal"}""", true },
        { "manage_account", """{"action":"request_deletion"}""", true },
        { "manage_account", """{"action":"confirm_deletion","code":"123456"}""", true },
        { "manage_api_keys", """{"action":"revoke"}""", true },
        { "manage_calendar_sync", """{"action":"sync_now"}""", true },
        { "update_notifications", """{"action":"test_push"}""", true },
        { "update_notifications", """{"action":"mark_all_read"}""", false },
        { "create_tag", """{"name":"Health","color":"#7c3aed"}""", false }
    };

    [Theory]
    [MemberData(nameof(Calls))]
    public async Task McpMutation_RunsInNoReplayTransaction_ExactlyWhenItLeavesTheDatabase(
        string kind, string arguments, bool expectedCallsProvider)
    {
        using var provider = RealMediator.Create(_ => { });
        var mediator = RealMediator.Of(provider);
        var tools = new IAiTool[]
        {
            new ManageSubscriptionTool(mediator), new ManageAccountTool(mediator), new ManageApiKeysTool(mediator),
            new ManageCalendarSyncTool(mediator), new UpdateNotificationsTool(mediator), new CreateTagTool(mediator)
        };
        var sender = Substitute.For<ISender>();
        sender.Send(Arg.Any<ExecuteAgentMutationCommand>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<AgentExecuteOperationResponse>(null!));
        var executor = new IdempotentAgentOperationExecutor(sender, null!, new AgentCatalogService(tools), new AiToolRegistry(tools));
        var request = new AgentExecuteOperationRequest(Guid.NewGuid(), kind,
            JsonDocument.Parse(arguments).RootElement.Clone(), AgentExecutionSurface.Mcp, AgentAuthMethod.ApiKey);

        await executor.ExecuteAsync(request);

        await sender.Received(1).Send(
            Arg.Is<ExecuteAgentMutationCommand>(command => command.CallsProvider == expectedCallsProvider),
            Arg.Any<CancellationToken>());
    }
}
