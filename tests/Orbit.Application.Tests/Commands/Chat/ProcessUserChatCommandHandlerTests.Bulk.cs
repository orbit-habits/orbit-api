using System.Text.Json;
using System.Linq.Expressions;
using Orbit.Domain.Entities;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Habits.Commands;
using Orbit.Domain.Common;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

public partial class ProcessUserChatCommandHandlerTests
{
    [Theory]
    [InlineData("bulk_update_habits", "Change the description of all my habits", "{\"filter\":{\"all\":true},\"updates\":{\"description\":\"Shared\"}}")]
    public async Task Handle_FullSetBulkIntent_UsesOneApprovalPreviewBeyondPaginationCap(
        string operationId, string message, string arguments)
    {
        SetupUserAndPayGate();
        var habits = Enumerable.Range(1, 251).Select(index => CreateHabit($"Habit {index}")).ToArray();
        _habitRepo.FindAsync(Arg.Any<Expression<Func<Habit, bool>>>(),
                Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(), Arg.Any<CancellationToken>())
            .Returns(call => habits.Where(call.Arg<Expression<Func<Habit, bool>>>().Compile()).ToList());
        var tool = new BulkUpdateHabitsTool(_mediator);
        var handler = CreateHandler(tool);
        var held = HoldReplayWrites(tool);
        SetupAiResponse(ToolResponse(operationId, "bulk", arguments));
        AnswerAfterTools("Review the proposed changes.");

        var result = await handler.Handle(new ProcessUserChatCommand(UserId, message), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        held.Should().ContainSingle().Which.OperationId.Should().Be(operationId);
        var preview = result.Value.PendingOperations.Should().ContainSingle().Subject;
        preview.ChangeTargetCount.Should().Be(251);
        preview.Items.Should().HaveCount(251);
        preview.Items!.Select(item => item.EntityId).Should().BeEquivalentTo(habits.Select(habit => habit.Id));
        habits.Should().OnlyContain(habit => habit.Description == null && habit.NextDueDate == Today);
        await _mediator.DidNotReceive().Send(Arg.Any<BulkUpdateHabitsCommand>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_ACutAnswerWithACall_SaysThatItIsPartialAndRunsNoCall()
    {
        SetupUserAndPayGate();
        var tool = FakeTool("update_habit");
        tool.IsReadOnly.Returns(false);
        tool.ExecuteAsync(Arg.Any<JsonElement>(), UserId, Arg.Any<CancellationToken>())
            .Returns(new ToolResult(true));
        var handler = CreateHandler(tool);
        SetupAiResponse(ToolResponse("update_habit", "first", "{}"));
        _aiIntentService.ContinueAsync(Arg.Any<AiConversationContext>(), Arg.Any<IReadOnlyList<AiToolOutput>>(),
            Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(ToolResponse("update_habit", "cut_off", "{}") with
            {
                TextMessage = "First part",
                IsTruncated = true
            }));

        var result = await handler.Handle(new ProcessUserChatCommand(UserId, "Change descriptions"), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value.AiMessage.Should().Be("First part\n\nThis response was cut off before completion, so the result is partial.");
        await _operationExecutor.Received(1).ExecuteAsync(Arg.Any<AgentExecuteOperationRequest>(), Arg.Any<CancellationToken>());
        await _aiIntentService.ReceivedWithAnyArgs(1).ContinueAsync(default!, default!, default, default, default, default);
    }
}
