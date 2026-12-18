using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Tests.Chat.Tools;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>
/// The owner asked for weekly habits on chosen weekdays (thomasluizon/orbit-tickets#2877). The model sent a weekly shape,
/// the repair sent broken arguments, and the turn ended asking the person to send the message again. A refusal now goes
/// back with the field and the valid shape, and the person reads only what to change or that the fault is ours.
/// </summary>
public partial class ProcessUserChatCommandHandlerTests
{
    private static AiResponse Refused(string id) => ChangeList(null, true, ExternalChange(id, "refused"));

    private void RefuseExternalNote(string? code) => _operationExecutor.ExecuteAsync(
            Arg.Is<AgentExecuteOperationRequest>(request => request.OperationId == ExternalTool
                && request.Arguments.GetProperty("note").GetString() == "refused"), Arg.Any<CancellationToken>())
        .Returns(new AgentExecuteOperationResponse(new AgentOperationResult(ExternalTool, ExternalTool, AgentRiskClass.Low,
            AgentConfirmationRequirement.FreshConfirmation, AgentOperationStatus.Failed, PolicyReason: "Raw refusal.",
            ErrorCode: code, Access: "write")));

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task RefusalRepair_ARefusedCallReturnsItsFieldAndShapeAndTheCorrectionPrepares(int refusals)
    {
        var run = await RunChangeListAsync("pt-BR", _ => Refused("first"),
            _ => [.. Enumerable.Range(1, refusals - 1).Select(index => Refused($"again-{index}")),
                ChangeList(null, true, ExternalChange("fixed", "weekly"))],
            (_, _) => RefuseExternalNote(DomainErrors.DaysRequireQuantityOne.Code));

        var error = JsonSerializer.SerializeToElement(run.ToolResults[0][0].Payload).GetProperty("errors")[0];
        error.GetProperty("path").GetString().Should().Be("days");
        error.GetProperty("message").GetString().Should().Contain(HabitModelInstructions.WeekdayShape);
        run.Result.Value.PendingOperations.Should().ContainSingle();
        run.Result.Value.AiMessage.Should().NotContain("Raw refusal").And.NotBe(ServerErrorFor("pt-BR"));
    }

    [Theory]
    [InlineData("en", null)]
    [InlineData("pt-BR", null)]
    [InlineData("en", "DAYS_REQUIRE_QUANTITY_ONE")]
    public async Task RefusalRepair_AFailureThatStaysIsAnErrorOnOurSide(string language, string? code)
    {
        var run = await RunChangeListAsync(language, _ => Refused("first"), _ => [Refused("second"), Refused("third")],
            (_, _) => RefuseExternalNote(code));

        run.Result.Value.AiMessage.Should().Be(ServerErrorFor(language));
        (await run.Store.GetAwaitingAsync(UserId)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("en", "Set the end time after the start time. Nothing is waiting for your approval yet.")]
    [InlineData("pt-BR", "Defina o horário de fim depois do horário de início. Por enquanto, nada está esperando a sua aprovação.")]
    public async Task RefusalRepair_ALimitThatOnlyThePersonCanSettleSaysWhatToChange(string language, string expected)
    {
        var run = await RunChangeListAsync(language, _ => Refused("first"), _ => [Refused("second"), Refused("third")],
            (_, _) => RefuseExternalNote(DomainErrors.EndTimeBeforeStartTime.Code));

        run.Result.Value.AiMessage.Should().Be(expected);
    }

    [Fact]
    public async Task RefusalRepair_AWrongNestedFieldIsNamedByItsLeafPathAndForm()
    {
        using var pipeline = new ChatToolPipeline();
        var args = JsonDocument.Parse("""
            {"habits":[{"title":"Lixo","frequency_unit":"Day","frequency_quantity":1,"days":["Seg"],"due_time":"17h"}]}
            """).RootElement;

        var check = await new BulkCreateHabitsTool(pipeline.Mediator).CheckArgumentsAsync(args, UserId, CancellationToken.None);
        var error = ChangeListCompiler.ErrorOf("lixo", null,
            new AiToolCallResult("bulk_create_habits", "lixo", false, null, null, check.Error), null);

        error.Code.Should().Be("invalid_arguments");
        error.Path.Should().Be("habits[0].days[0]");
        error.Message.Should().Contain("habits[0].days[0] takes Sunday, Monday")
            .And.Contain("habits[0].due_time takes HH:mm");
    }

    [Fact]
    public async Task RefusalRepair_AnUncorrectedWriteOnTheOldPathIsAnErrorOnOurSide()
    {
        SetupUserAndPayGate();
        var checks = 0;
        var tool = new CheckRejectionTool(RecoveryCreateHabitTool(), _ => ++checks is 1 or 3);
        var handler = CreateHandler(tool);
        InstallCorrectionGateway(tool);
        SetupAiResponse(ToolResponse(tool.Name, "refused", ProductionAdaptationArguments));
        QueueCorrection(ParseArguments(ProductionAdaptationArguments));

        var result = await handler.Handle(new ProcessUserChatCommand(UserId, "Create the adaptation habit."), default);

        result.Value.AiMessage.Should().Be(ServerErrorFor("en"));
        result.Value.Actions.Should().ContainSingle(action => action.Error == ServerErrorFor("en"));
    }

    private static string ServerErrorFor(string language) => ErrorCopy.Resolve("chat.answer.serverError", language == "pt-BR");
}
