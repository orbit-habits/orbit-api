using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Application.Tests.Chat.Tools;
using Orbit.Domain.Common;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Services;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>
/// A request for weekly habits on chosen weekdays ended with an error for the person, because the model sent a weekly
/// shape that the domain refuses (thomasluizon/orbit-tickets#2877). The refusal goes back to the model, and the turn
/// ends with the preview or one question.
/// </summary>
public partial class ProcessUserChatCommandHandlerTests
{
    private const string WeekdayRequest =
        "O lixo passa segunda, quarta e sexta e o reciclável quinta, no final da tarde. Cria os hábitos semanais para tirar o lixo.";

    private static AiResponse TrashHabits(string id, string frequencyUnit) => ChangeList(null, true, (id, "bulk_create_habits", new
    {
        habits = new[]
        {
            TrashHabit("Tirar o lixo", frequencyUnit, "Monday", "Wednesday", "Friday"),
            TrashHabit("Tirar o reciclável", frequencyUnit, "Thursday")
        }
    }));

    private static object TrashHabit(string title, string frequencyUnit, params string[] days) =>
        new { title, frequency_unit = frequencyUnit, frequency_quantity = frequencyUnit == "Week" ? days.Length : 1, days, due_time = "17:00" };

    [Fact]
    public async Task RefusalRepair_ARefusedWeeklyCallIsCorrectedAndEndsWithOnePreview()
    {
        var run = await RunWeekdayRequestAsync(TrashHabits("corrected", "Day"));

        ShouldReturnTheRefusalToTheModel(run);
        run.Result.Value.PendingOperations.Should().ContainSingle().Subject.Items.Should().HaveCount(2);
        run.Result.Value.Actions.Should().NotContain(action => action.Error != null);
        run.Result.Value.AiMessage.Should().NotContain(DomainErrors.DaysRequireQuantityOne.Message)
            .And.NotBe(ErrorCopy.Resolve("chat.answer.serverError", true));
    }

    [Fact]
    public async Task RefusalRepair_ARefusedWeeklyCallCanEndWithOneQuestion()
    {
        var run = await RunWeekdayRequestAsync(ToolResponse("ask", "time", ChoiceArguments));

        ShouldReturnTheRefusalToTheModel(run);
        run.Result.Value.Parts!.OfType<ChatBlockPart>().Should().ContainSingle().Which.Kind.Should().Be("choice");
        run.Result.Value.PendingOperations.Should().BeNullOrEmpty();
        run.Result.Value.Actions.Should().NotContain(action => action.Error != null);
        run.Result.Value.AiMessage.Should().NotContain(DomainErrors.DaysRequireQuantityOne.Message);
    }

    private static void ShouldReturnTheRefusalToTheModel(ChangeListRun run)
    {
        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        var error = ErrorsOf(run.ToolResults[0][0]).Should().ContainSingle().Subject;
        error.Code.Should().Be(DomainErrors.DaysRequireQuantityOne.Code);
        error.Path.Should().Be("days");
        error.Message.Should().Contain(HabitModelInstructions.WeekdayShape);
    }

    private async Task<ChangeListRun> RunWeekdayRequestAsync(AiResponse repair)
    {
        using var pipeline = new ChatToolPipeline();
        var create = new BulkCreateHabitsTool(pipeline.Mediator);
        return await RunChangeListAsync("pt-BR", _ => TrashHabits("weekly", "Week"), _ => [repair, Text("pt-BR")],
            (store, _) => HoldCheckedWritesIn(store, create), message: WeekdayRequest, tools: [create, RealAskTool()]);
    }

    /// <summary>The executor runs the argument check of the tool before it holds a write, as the real executor does.</summary>
    private void HoldCheckedWritesIn(PendingAgentOperationStore store, BulkCreateHabitsTool tool)
    {
        var previewer = new PendingOperationChangePreviewer(_habitRepo, _goalRepo, _tagRepo, _userDateService, new AiToolRegistry([tool]));
        _operationExecutor.ExecuteAsync(Arg.Is<AgentExecuteOperationRequest>(request => request.OperationId == tool.Name),
                Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var request = call.Arg<AgentExecuteOperationRequest>();
                var check = await tool.CheckArgumentsAsync(request.Arguments, UserId, call.Arg<CancellationToken>());
                var operation = new AgentOperationResult(tool.Name, tool.Name, AgentRiskClass.Low,
                    AgentConfirmationRequirement.FreshConfirmation, AgentOperationStatus.PendingConfirmation, Access: "write");
                if (check.IsFailure)
                    return new AgentExecuteOperationResponse(operation with
                    {
                        Status = AgentOperationStatus.Failed,
                        PolicyReason = check.Error,
                        ErrorCode = check.ErrorCode
                    });
                var preview = (await previewer.PreviewAsync(UserId, request.OperationId, request.Arguments)).Value!;
                var pending = StoreHeldWrite(store, tool.Name, request.Arguments.GetRawText(), preview.PreviewFingerprint!);
                return new AgentExecuteOperationResponse(operation,
                    PendingOperation: pending with { Changes = preview.Changes, ChangeTargetCount = preview.ChangeTargetCount, Items = preview.Items });
            });
    }
}
