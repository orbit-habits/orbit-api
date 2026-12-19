using System.Linq.Expressions;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Tools;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>
/// A typed answer to a question card whose tool call names a habit id that no habit has
/// (thomasluizon/orbit-tickets#2914). The reference check of the chat boundary turns the call down, and the turn still ends with a reply.
/// </summary>
public partial class ProcessUserChatCommandHandlerTests
{
    private const string SimplifyAnswer = "I almost never remember to mark it, it feels like too much. Try 3";

    private const string SimplifyReply = "I can set Diario to 3 days a week. Should I do that?";

    private async Task<(Result<ChatResponse> Result, IssuedAiBlock Block)> AnswerSimplifyCardAsync(
        string operationId, string access, Func<Habit, AiResponse[]> rounds)
    {
        SetupUserAndPayGate();
        _shortReferences = true;
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring,
            UserId, "Diario", FrequencyUnit.Day, 1, Today)).Value;
        _habitRepo.FindAsync(Arg.Any<Expression<Func<Habit, bool>>>(), Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(),
            Arg.Any<CancellationToken>()).Returns(new[] { habit });
        var tool = FakeTool(operationId);
        tool.IsReadOnly.Returns(access == "read");
        tool.ExecuteAsync(Arg.Any<System.Text.Json.JsonElement>(), UserId, Arg.Any<CancellationToken>())
            .Returns(new ToolResult(true, EntityId: habit.Id.ToString(), EntityName: habit.Title));
        var handler = CreateHandler(tool);
        var block = RetryBlock(new("question", "", [], [], Questions:
            [new("simplify", "singleChoice", "What would you like simplified about Diario?",
                [new("frequency", "How often"), new("title", "The name")], AllowFreeText: true)]));
        var replies = rounds(habit);
        SetupAiResponse(replies[0]);
        _aiIntentService.ContinueWithToolResultsAsync(Arg.Any<AiConversationContext>(), Arg.Any<IReadOnlyList<AiToolCallResult>>(),
                Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(replies[1]), [.. replies[2..].Select(Result.Success)]);

        var result = await handler.Handle(new(UserId, "Answer",
            BlockAnswer: new(block.Id, [], Answers: [new("simplify", [], FreeText: SimplifyAnswer)]),
            ClientContext: new(SupportsParts: true, Locale: "en")), default);
        return (result, block);
    }

    private static AiResponse UnknownHabitCall(string operationId) =>
        ToolResponse(operationId, "unknown", $"{{\"habit_id\":\"{Guid.NewGuid()}\"}}");

    [Theory]
    [InlineData("get_habit_metrics", "read")]
    [InlineData("update_habit", "write")]
    public async Task CardAnswer_ToolCallNamesAnUnknownHabit_EndsWithTheReplyOfTheModel(string operationId, string access)
    {
        var (result, block) = await AnswerSimplifyCardAsync(operationId, access,
            _ => [UnknownHabitCall(operationId), new AiResponse { TextMessage = SimplifyReply }]);

        result.IsSuccess.Should().BeTrue(result.Error);
        result.Value.AiMessage.Should().Be(SimplifyReply);
        block.ResponseJson.Should().NotBeNull("the card keeps the reply that the app shows");
        await _aiIntentService.Received(1).ContinueWithToolResultsAsync(Arg.Any<AiConversationContext>(),
            Arg.Is<IReadOnlyList<AiToolCallResult>>(results => results.Count == 1 && !results[0].Success
                && results[0].Error!.Contains("unknown_reference")),
            Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>());
    }

    /// <summary>A failed read changed nothing, so the reply shows no failure row for it.</summary>
    [Fact]
    public async Task CardAnswer_ReadOfAnUnknownHabitThenTheRightHabit_ReportsNoDenial()
    {
        var (result, _) = await AnswerSimplifyCardAsync("get_habit_metrics", "read", habit =>
        [
            UnknownHabitCall("get_habit_metrics"),
            ToolResponse("get_habit_metrics", "known", $"{{\"habit_id\":\"{habit.Id}\"}}"),
            new AiResponse { TextMessage = SimplifyReply }
        ]);

        result.IsSuccess.Should().BeTrue(result.Error);
        result.Value.AiMessage.Should().Be(SimplifyReply);
        result.Value.PolicyDenials.Should().BeNullOrEmpty();
        result.Value.Operations.Should().NotContain(operation => operation.Status == AgentOperationStatus.Denied);
        await _operationExecutor.Received(1).ExecuteAsync(
            Arg.Is<AgentExecuteOperationRequest>(request => request.OperationId == "get_habit_metrics"),
            Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// A read of an unknown habit leaves the correction list of a card answer turn, so a denied write beside a prepared
    /// write still gets its one correction and prepares.
    /// </summary>
    [Fact]
    public async Task CardAnswer_ReadOfAnUnknownHabitBesideADeniedWrite_StillCorrectsTheWrite()
    {
        _shortReferences = true;
        var run = await RunDeniedAnswerTurnAsync("en", children => [Calls(CorrectedRename(children)), Text("en")],
            first: children => Calls(ReadUnknown(), Run4Rename(children), Run4Delete(children)),
            tools: [FakeTool("query_habits")]);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.Result.Value.PendingOperations!.SelectMany(operation => operation.Items!).Select(item => item.EntityId)
            .Should().BeEquivalentTo(run.Children.Select(child => child.Id));
        run.Result.Value.PolicyDenials.Should().BeNullOrEmpty();
    }
}
