using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Application.Habits.Commands;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>
/// A log request on the <c>ai_change_plan</c> path whose first model call only reads
/// (thomasluizon/orbit-tickets#2707). The server reads no words of the person, so <c>orbit_read_complete</c> alone
/// ends the turn at the read. The declaration of each read tool tells the model when the value is false.
/// </summary>
public partial class ProcessUserChatCommandHandlerTests
{
    [Fact]
    public async Task ChangePlanReadFlag_IsFalseForARequestThatChangesRecords()
    {
        var request = await CaptureTurnRequestAsync(changePlan: true, flags: FeatureFlagKeys.AiBlockFirst);

        Declaration(request, "query_habits").GetProperty("parameters").GetProperty("properties")
            .GetProperty("orbit_read_complete").GetProperty("description").GetString()
            .Should().Contain("False when the request asks to log, skip, create, change or delete anything");
    }

    [Theory]
    [InlineData(true, 0, 0)]
    [InlineData(false, 1, 1)]
    public async Task ChangePlanLogRequest_EndsAtItsReadOnlyWhenTheModelMarksTheReadComplete(
        bool readComplete, int continuations, int previews)
    {
        SetupUserAndPayGate();
        EnableChangePlan(FeatureFlagKeys.AiBlockFirst);
        var water = CreateHabit("Water");
        var walk = CreateHabit("Walk");
        SetupSelectionHabits(water, walk);
        var query = new QueryHabitsTool(_habitRepo, _userRepo, _userDateService, _scheduleLogReader);
        var log = new BulkLogHabitsTool(_mediator, _habitRepo, _userDateService,
            new BulkHabitReplayPlanner(Substitute.For<IIdempotencyContext>(), Substitute.For<IIdempotencyStore>(), _unitOfWork));
        var handler = CreateHandler(query, log);
        var held = HoldSelectionReplayWrites(query, log);
        SetupAiResponse(new AiResponse
        {
            ConversationContext = TestConversationContext,
            ToolCalls = [new(query.Name, "lookup", ParseArguments($$"""{"orbit_read_complete":{{(readComplete ? "true" : "false")}}}"""))]
        });
        _aiIntentService.ContinueWithToolResultsAsync(Arg.Any<AiConversationContext>(),
                Arg.Any<IReadOnlyList<AiToolCallResult>>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Orbit.Domain.Common.Result.Success(new AiResponse
            {
                ConversationContext = TestConversationContext,
                ToolCalls = [new(log.Name, "log", JsonSerializer.SerializeToElement(
                    new { habit_ids = new[] { water.Id, walk.Id }, orbit_write_complete = true }))]
            }));

        var result = await handler.Handle(new(UserId, "Log water and walk",
            ClientContext: new(SupportsParts: true, PartKinds: ["habitList"], SupportsPendingOperationChanges: true)), default);

        result.IsSuccess.Should().BeTrue(result.Error);
        await _aiIntentService.Received(continuations).ContinueWithToolResultsAsync(Arg.Any<AiConversationContext>(),
            Arg.Any<IReadOnlyList<AiToolCallResult>>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>());
        held.Should().HaveCount(previews);
    }
}
