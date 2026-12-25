using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Habits.Commands;
using Orbit.Domain.Enums;
using Orbit.Domain.Common;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

public sealed partial class ChatWriteHoldHandlerTests
{
    private static JsonElement GateSixCapture(string name) => JsonDocument.Parse(File.ReadAllText(
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "GateSix", name + ".json"))).RootElement.Clone();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GateSix_CompleteWriteRoundRetainsMedicalItemsAndAvoidPolarity(bool medical)
    {
        _user.SetLanguage(medical ? "en" : "pt-BR");
        ParentAccount(medical ? "en" : "pt-BR");
        var captured = GateSixCapture(medical ? "composition-medical-batch-en-r1" : "composition-avoid-form-pt-BR-r3");
        var first = captured.GetProperty("toolCalls")[0];
        var args = JsonNode.Parse(first.GetProperty("arguments").GetRawText())!.AsObject();
        ScriptToolCall(args.ToJsonString(), first.GetProperty("name").GetString()!);

        var result = await CreateHandler().Handle(new(_userId, medical
            ? "10/26 cholesterol exam at 15:50 at home. 10/30 other blood tests at 13:30 at home. For the exam on 10/30: stop multivitamins three days before, skip Muay Thai 24 hours before and fast until collection."
            : "quero parar de fumar", ClientContext: new(SupportsParts: true, SupportsPendingOperationChanges: true)), default);

        result.IsSuccess.Should().BeTrue(result.Error);
        var pending = result.Value.PendingOperations.Should().ContainSingle().Which;
        pending.Items.Should().HaveCount(medical ? 5 : 1);
        var stored = _pendingOperationStore.GetExecution(_userId, pending.Id)!;
        stored.Arguments.GetRawText().Should().NotContain("orbit_write_complete");
        if (medical)
        {
            var items = stored.Arguments.GetProperty("habits");
            items[0].GetProperty("due_time").GetString().Should().Be("15:50");
            items[1].GetProperty("due_time").GetString().Should().Be("13:30");
            items[2].GetProperty("end_date").GetString().Should().Be("2026-10-30");
            items[3].GetProperty("due_date").GetString().Should().Be("2026-10-29");
        }
        else
        {
            stored.Arguments.GetProperty("habits")[0].GetProperty("title").GetString().Should().Be("Fumar");
            stored.Arguments.GetProperty("habits")[0].GetProperty("is_bad_habit").GetBoolean().Should().BeTrue();
        }
        result.Value.AiMessage.Should().Be(ModelAnswer);
    }

    [Fact]
    public async Task GateSix_RenameAndSkipUseOneApprovalWithAnExplicitSkipAction()
    {
        var habits = ParentAccount("en");
        ScriptToolCall("{}", "update_habit");
        var captured = GateSixCapture("compound-update-skip-en-r2");
        var calls = captured.GetProperty("toolCalls").EnumerateArray().Select((call, index) =>
        {
            var args = JsonNode.Parse(call.GetProperty("arguments").GetRawText())!.AsObject();
            args["habit_id"] = habits[index].Id.ToString();
            if (index == 1) args["date"] = Today.ToString("yyyy-MM-dd");
            return new AiToolCall(call.GetProperty("name").GetString()!, "capture_" + index, JsonSerializer.SerializeToElement(args));
        }).ToArray();
        _aiIntentService.SendWithToolsAsync(Arg.Any<AiToolRequest>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new AiResponse { ToolCalls = calls, ConversationContext = new() }));

        var result = await CreateHandler().Handle(new(_userId, "Rename Post Lunch to Drink water and skip Before Bed today"), default);

        result.IsSuccess.Should().BeTrue(result.Error);
        var pending = result.Value.PendingOperations.Should().ContainSingle().Which;
        var stored = _pendingOperationStore.GetExecution(_userId, pending.Id)!;
        stored.OperationId.Should().Be(AccountChangeSet.OperationName);
        pending.Items.Should().HaveCount(2);
        pending.Items!.Single(item => item.EntityId == habits[1].Id).Fields.Should()
            .Contain(field => field.Field == "action" && field.NewValue == "Skip" && !field.IsEditable);
        habits[0].Title.Should().Be("Post Lunch");
        habits[1].NextDueDate.Should().Be(Today);
        _mediator.Send(Arg.Any<UpdateHabitFieldsCommand>(), Arg.Any<CancellationToken>()).Returns(Result.Success("updated"));
        SkipSucceeds();
        var confirmation = _pendingOperationStore.Confirm(_userId, pending.Id)!;
        var approved = await _executor.ExecuteAsync(new(_userId, stored.OperationId, stored.Arguments,
            stored.Surface, AgentAuthMethod.Jwt, ConfirmationToken: confirmation.ConfirmationToken));
        approved.Operation.Status.Should().Be(AgentOperationStatus.Succeeded, approved.Operation.PolicyReason);
        await _mediator.Received(1).Send(Arg.Is<BulkSkipHabitsCommand>(command => command.Items.Single().HabitId == habits[1].Id
            && command.Items.Single().Date == Today), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void GateSix_SkipWithActiveStreakRewardsJoinsAtomicBundles()
    {
        new SkipHabitTool(_mediator, _habitRepo).Should().BeAssignableTo<ITransactionalAiTool>(
            "the streak reward of a skip waits for the commit, so the skip joins a change set");
    }
}
