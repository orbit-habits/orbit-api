using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Services;
using Orbit.Application.Tests.Common;

using Orbit.Application.Tests.Chat;

namespace Orbit.Application.Tests.Commands.Chat;

public partial class ProcessUserChatCommandHandlerTests
{
    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    public async Task ProactiveWriteReplay_UnsupportedClientStagesCapturedWritesWithEmptySuggestions(string placeholder)
    {
        SetupUserAndPayGate();
        EnableParts();
        _mediator.Send(Arg.Any<CheckChatCommandQuery>(), Arg.Any<CancellationToken>()).Returns(Result.Success());
        _unitOfWork.PassThroughTransactions<AgentExecuteOperationResponse>();
        _pendingOperationStore.ReviseAsync(UserId, Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<PendingOperationChangePreview?>()).Returns(true);
        var tool = new BulkCreateHabitsTool(_mediator);
        var handler = CreateHandler(tool);
        var catalog = new AgentCatalogService([tool]);
        var policy = Substitute.For<IAgentPolicyEvaluator>();
        policy.EvaluateAsync(Arg.Any<AgentPolicyEvaluationContext>()).Returns(call => new AgentPolicyDecision(
            AgentPolicyDecisionStatus.ConfirmationRequired, catalog.GetCapability(call.Arg<AgentPolicyEvaluationContext>().CapabilityId)!,
            PendingOperation: new(Guid.NewGuid(), call.Arg<AgentPolicyEvaluationContext>().CapabilityId, "Create habit", "Preview", AgentRiskClass.Low,
                AgentConfirmationRequirement.FreshConfirmation, TimeProvider.System.GetUtcNow().UtcDateTime.AddMinutes(10))));
        var ownership = Substitute.For<IAgentTargetOwnershipService>();
        ownership.GetDenialReasonAsync(Arg.Any<string>(), UserId, Arg.Any<JsonElement>(), Arg.Any<CancellationToken>()).Returns((string?)null);
        var real = new AgentOperationExecutor(catalog, policy, Substitute.For<IAgentAuditService>(), ownership,
            Substitute.For<IAgentStepUpAuthorizationBridge>(), new([tool]),
            new PendingOperationChangePreviewer(_habitRepo, _goalRepo, _tagRepo, _userDateService, new([tool])),
            _pendingOperationStore, _unitOfWork, NullLogger<AgentOperationExecutor>.Instance);
        _operationExecutor.ExecuteAsync(Arg.Any<AgentExecuteOperationRequest>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var outcome = await real.ExecuteAsync(call.Arg<AgentExecuteOperationRequest>(), call.Arg<CancellationToken>());
                outcome.Operation.Status.Should().Be(AgentOperationStatus.PendingConfirmation, JsonSerializer.Serialize(outcome));
                return outcome;
            });
        var fixture = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures",
            "GateNineMedical", "g9i-composition-medical-batch-pt-BR-r3.json")))!;
        var arguments = fixture["toolCalls"]!.AsArray().Single(call => call!["name"]!.GetValue<string>() == tool.Name)!["arguments"]!.DeepClone().AsObject();
        foreach (var item in arguments["habits"]!.AsArray()) item!["suggested_fields"] = JsonNode.Parse(placeholder);
        SetupAiResponse(ToolResponse(tool.Name, "captured", arguments.ToJsonString()));

        var result = await handler.Handle(new(UserId, "Continue.",
            ClientContext: OfferClient("pt-BR") with { SupportsProactiveOffers = false }), default);

        result.IsSuccess.Should().BeTrue(result.Error);
        result.Value.PendingOperations.Should().ContainSingle().Which.Items.Should().NotBeEmpty();
        await _operationExecutor.Received(1).ExecuteAsync(Arg.Is<AgentExecuteOperationRequest>(request =>
            request.OperationId == tool.Name), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("en", "repeat")]
    [InlineData("pt-BR", "repeat")]
    [InlineData("en", "nested")]
    [InlineData("pt-BR", "nested")]
    [InlineData("en", "dated")]
    [InlineData("pt-BR", "dated")]
    public async Task ProactiveWriteReplay_RealExecutorStagesSuggestedFieldsInTheOnlyApprovalPreview(string locale, string mode)
    {
        var owner = User.Create("Alex", "alex@test.com").Value;
        SetupUserAndPayGate(owner);
        EnableParts();
        _userDateService.GetUserTimeZoneAsync(UserId, Arg.Any<CancellationToken>()).Returns(TimeZoneInfo.Utc);
        _mediator.Send(Arg.Any<CheckChatCommandQuery>(), Arg.Any<CancellationToken>()).Returns(Result.Success());
        _unitOfWork.PassThroughTransactions<AgentExecuteOperationResponse>();
        var tool = new BulkCreateHabitsTool(_mediator);
        var handler = CreateHandler(tool);
        var catalog = new AgentCatalogService([tool]);
        var policy = Substitute.For<IAgentPolicyEvaluator>();
        var pendingId = Guid.NewGuid();
        policy.EvaluateAsync(Arg.Any<AgentPolicyEvaluationContext>()).Returns(call =>
        {
            var context = call.Arg<AgentPolicyEvaluationContext>();
            using var args = JsonDocument.Parse(context.OperationArgumentsJson!);
            var row = args.RootElement.GetProperty("habits")[0];
            if (mode == "nested")
                row.GetProperty("sub_habits")[0].GetProperty("repeat_reminder").GetProperty("interval_minutes").GetInt32().Should().Be(120);
            else if (mode != "dated")
                row.GetProperty("repeat_reminder").GetProperty("interval_minutes").GetInt32().Should().Be(120);
            var capability = catalog.GetCapability(context.CapabilityId)!;
            return new AgentPolicyDecision(AgentPolicyDecisionStatus.ConfirmationRequired, capability,
                PendingOperation: new(pendingId, capability.Id, "Create habit", "Preview", AgentRiskClass.Low,
                    AgentConfirmationRequirement.FreshConfirmation, TimeProvider.System.GetUtcNow().UtcDateTime.AddMinutes(10)));
        });
        _pendingOperationStore.ReviseAsync(UserId, pendingId, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<PendingOperationChangePreview?>()).Returns(true);
        var ownership = Substitute.For<IAgentTargetOwnershipService>();
        ownership.GetDenialReasonAsync(Arg.Any<string>(), UserId, Arg.Any<JsonElement>(), Arg.Any<CancellationToken>()).Returns((string?)null);
        var real = new AgentOperationExecutor(catalog, policy, Substitute.For<IAgentAuditService>(),
            ownership, Substitute.For<IAgentStepUpAuthorizationBridge>(),
            new([tool]), new PendingOperationChangePreviewer(_habitRepo, _goalRepo, _tagRepo, _userDateService, new([tool])),
            _pendingOperationStore, _unitOfWork, NullLogger<AgentOperationExecutor>.Instance);
        _operationExecutor.ExecuteAsync(Arg.Any<AgentExecuteOperationRequest>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var outcome = await real.ExecuteAsync(call.Arg<AgentExecuteOperationRequest>(), call.Arg<CancellationToken>());
                outcome.Operation.Status.Should().Be(AgentOperationStatus.PendingConfirmation, JsonSerializer.Serialize(outcome));
                return outcome;
            });
        var draft = JsonNode.Parse(ProactiveWriteDraft(locale, mode))!.AsObject();
        draft.Remove("orbit_write_complete");
        if (mode == "dated")
        {
            draft["reminder_enabled"] = true;
            draft["reminder_times"] = new JsonArray(30);
            foreach (var field in new[] { "reminder_enabled", "reminder_times" }) draft["suggested_fields"]!.AsArray().Add(field);
        }
        SetupAiResponse(ToolResponse(tool.Name, "create", $$"""{"habits":[{{draft.ToJsonString()}}]}"""));
        AnswerAfterTools("Review the preview.");
        var result = await handler.Handle(new(UserId, "Prepare the requested preview.", ClientContext: OfferClient(locale)), default);
        SentOutput().Error().Should().BeNull();
        result.IsSuccess.Should().BeTrue(result.Error);
        var preview = result.Value.PendingOperations.Should().ContainSingle().Which;
        preview.Items!.Single().Fields.Should().Contain(field => field.Field == (mode == "nested" ? "sub_habits/0/repeat_reminder" : mode == "dated" ? "reminder_times" : "repeat_reminder")
            && field.Provenance == "suggested" && field.Removal != null && field.IsEditable);
        if (mode == "dated")
        {
            var fields = preview.Items!.Single().Fields;
            fields.Single(field => field.Field == "reminder_times").Removal!.Fields
                .Should().BeEquivalentTo("reminder_enabled", "reminder_times");
            fields.Single(field => field.Field == "due_time").Provenance.Should().Be("requested");
        }
        if (mode == "nested") preview.Items!.Single().Fields.Should().Contain(field => field.Field == "sub_habits"
            && field.Provenance == "suggested" && field.Removal != null && field.IsEditable);
        preview.NextAction.Should().BeNull();
        result.Value.AiMessage.Should().Be("Review the preview.");
        await toolMediatorWasNotDispatched();

        async Task toolMediatorWasNotDispatched() => await _mediator.DidNotReceive().Send(
            Arg.Any<Orbit.Application.Habits.Commands.BulkCreateHabitsCommand>(), Arg.Any<CancellationToken>());
    }

    private static string ProactiveWriteDraft(string locale, string mode)
    {
        if (mode == "dated")
            return File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ProactiveOffers", $"r9i-dated-task-{locale}.json"));
        return mode == "nested" ? JsonSerializer.Serialize(new
        {
            title = locale == "en" ? "Routine" : "Rotina",
            frequency_unit = "Day",
            frequency_quantity = 1,
            sub_habits = new[] { new { title = locale == "en" ? "Water" : "Água",
                repeat_reminder = new { interval_minutes = 120 }, reminder_enabled = true,
                suggested_fields = new[] { "repeat_reminder", "reminder_enabled" } } },
            suggested_fields = new[] { "sub_habits" }
        }) : JsonSerializer.Serialize(new
        {
            title = locale == "en" ? "Water" : "Água",
            is_general = true,
            repeat_reminder = new { interval_minutes = 120, active_start = "08:00", active_end = "20:00" },
            suggested_fields = new[] { "repeat_reminder" }
        });
    }
}
