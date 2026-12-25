using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Tests.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Services;

using Orbit.Application.Tests.Chat;

namespace Orbit.Application.Tests.Commands.Chat;

public partial class ProcessUserChatCommandHandlerTests
{
    private static AiToolCall R9fCall(string capture, string name)
    {
        using var file = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory,
            "Fixtures", "ProactiveOffers", "offers-" + capture + ".json")));
        var call = file.RootElement.GetProperty("toolCalls").EnumerateArray().First(item => item.GetProperty("name").GetString() == name);
        return new(name, "captured", call.GetProperty("arguments").Clone());
    }

    private List<AgentExecuteOperationResponse> R9fWriteExecutor(params IAiTool[] tools)
    {
        _unitOfWork.PassThroughTransactions<AgentExecuteOperationResponse>();
        _mediator.Send(Arg.Any<CheckChatCommandQuery>(), Arg.Any<CancellationToken>()).Returns(Result.Success());
        _userDateService.GetUserTimeZoneAsync(UserId, Arg.Any<CancellationToken>()).Returns(TimeZoneInfo.Utc);
        var catalog = new AgentCatalogService(tools);
        var policy = Substitute.For<IAgentPolicyEvaluator>();
        policy.EvaluateAsync(Arg.Any<AgentPolicyEvaluationContext>()).Returns(call =>
        {
            var capability = catalog.GetCapability(call.Arg<AgentPolicyEvaluationContext>().CapabilityId)!;
            return new AgentPolicyDecision(AgentPolicyDecisionStatus.ConfirmationRequired, capability,
                PendingOperation: new(Guid.NewGuid(), capability.Id, "Preview", "Preview", AgentRiskClass.Low,
                    AgentConfirmationRequirement.FreshConfirmation, TimeProvider.System.GetUtcNow().UtcDateTime.AddMinutes(10)));
        });
        _pendingOperationStore.ReviseAsync(UserId, Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<PendingOperationChangePreview?>()).Returns(true);
        var registry = new AiToolRegistry(tools);
        var ownership = Substitute.For<IAgentTargetOwnershipService>();
        ownership.GetDenialReasonAsync(Arg.Any<string>(), UserId, Arg.Any<JsonElement>(), Arg.Any<CancellationToken>()).Returns((string?)null);
        var real = new AgentOperationExecutor(catalog, policy, Substitute.For<IAgentAuditService>(),
            ownership, Substitute.For<IAgentStepUpAuthorizationBridge>(), registry,
            new PendingOperationChangePreviewer(_habitRepo, _goalRepo, _tagRepo, _userDateService, registry, templateRepository: _checklistTemplateRepo),
            _pendingOperationStore, _unitOfWork, NullLogger<AgentOperationExecutor>.Instance);
        _aiIntentService.ContinueAsync(Arg.Any<AiConversationContext>(), Arg.Any<IReadOnlyList<AiToolOutput>>(),
            Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>()).Returns(Result.Success(new AiResponse { TextMessage = "Ready." }));
        var outcomes = new List<AgentExecuteOperationResponse>();
        _operationExecutor.ExecuteAsync(Arg.Any<AgentExecuteOperationRequest>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            var result = await real.ExecuteAsync(call.Arg<AgentExecuteOperationRequest>(), call.Arg<CancellationToken>());
            outcomes.Add(result);
            return result;
        });
        return outcomes;
    }

    [Theory]
    [InlineData("en", "repeat-en-r1")]
    [InlineData("pt-BR", "repeat-pt-BR-r3")]
    public async Task OfferFieldNames_DropUnsupportedNameBeforeTheOnlyApprovalPreview(string language, string capture)
    {
        SetupUserAndPayGate();
        EnableParts();
        var tool = new BulkCreateHabitsTool(_mediator);
        var handler = CreateHandler(tool);
        var outcomes = R9fWriteExecutor(tool);
        var accepted = R9fCall(capture, "create_habit");
        var invalid = JsonNode.Parse(accepted.Args.GetRawText())!.AsObject();
        invalid.Remove("orbit_write_complete");
        invalid["suggested_fields"]!.AsArray().Add("unsupported_offer_field");
        SetupAiResponse(new AiResponse
        {
            ToolCalls = [accepted with { Name = tool.Name, Args = JsonSerializer.SerializeToElement(new { habits = new[] { invalid } }) }],
            ConversationContext = TestConversationContext
        });

        var result = await handler.Handle(new(UserId, "Prepare the requested preview.", ClientContext: OfferClient(language)), default);
        SentOutput().Error().Should().BeNull();

        result.IsSuccess.Should().BeTrue(result.Error);
        outcomes.Select(value => value.Operation.Status).Should().Equal(AgentOperationStatus.PendingConfirmation);
        var preview = result.Value.PendingOperations.Should().ContainSingle().Which;
        var fields = preview.Items!.Single().Fields;
        fields.Should().Contain(field => field.Field == "title" && field.Provenance == "requested"
            && field.NewValue == accepted.Args.GetProperty("title").GetString());
        fields.Should().Contain(field => field.Field == "repeat_reminder" && field.Provenance == "suggested"
            && field.IsEditable && field.Removal != null);
        fields.Should().NotContain(field => field.Field == "unsupported_offer_field");
        await _mediator.DidNotReceive().Send(Arg.Any<Orbit.Application.Habits.Commands.BulkCreateHabitsCommand>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void R9f_ToolGuidancePinsDirectIdsAndDaySummaryChoice()
    {
        new QueryHabitsTool(_habitRepo, _userRepo, _userDateService, _scheduleLogReader).Description.Should()
            .Contain("Use an explicit habit ID supplied by the person directly in the matching write tool; no selection lookup or ask is needed.");
        new UpdateHabitTool(_habitRepo, _userDateService, _mediator).Description.Should()
            .Contain("Use an explicit habit ID supplied by the person directly; no selection lookup or ask is needed.");
        new GetHabitMonthTool(_mediator).Description.Should()
            .Contain("For a current-day summary, use get_daily_summary with relative_period: today. Reserve this tool for the requested habit-calendar window.");
        new GetDailySummaryTool(_mediator, _userDateService).Description.Should()
            .Contain("For a current-day summary, use this tool with relative_period: today.");
    }
}
