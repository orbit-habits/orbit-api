using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Models;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Tests.Common;

namespace Orbit.Application.Tests.Commands.Chat;

public partial class ProcessUserChatCommandHandlerTests
{
    [Fact]
    public async Task ConversationRecorder_UsesAcceptedTurnIdentity()
    {
        SetupUserAndPayGate();
        EnableRecording();
        SetupAiResponse(new AiResponse { TextMessage = "Reply" });
        var turnId = Guid.NewGuid();

        var result = await CreateHandler().Handle(new ProcessUserChatCommand(UserId, "Hello", TurnId: turnId), default);

        result.IsSuccess.Should().BeTrue();
        _ = _conversationRecorder.Received(1).RecordAsync(Arg.Is<ConversationTurnCapture>(turn => turn.TurnId == turnId));
    }

    [Theory]
    [InlineData(false, true)]
    public async Task ConversationRecorder_UnavailableBlockModeration_QueuesDiagnosticWithoutRunningTurn(bool flagged, bool unavailable)
    {
        SetupUserAndPayGate();
        EnableRecording();
        _unitOfWork.PassThroughTransactions<Result<PreparedAiBlockAnswer>>();
        var block = IssuedAiBlock.Create(UserId, new("choice", "When?",
            [new("a", "Morning"), new("b", "Evening")], []));
        _blockStore.GetAsync(block.Id, UserId, Arg.Any<CancellationToken>()).Returns(block);
        _moderation.CheckTextAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new ModerationResult(flagged, unavailable, []));

        var result = await CreateHandler().Handle(new(UserId, "My answer", BlockAnswer: new(block.Id, ["b"])), default);

        result.IsFailure.Should().BeTrue();
        _ = _conversationRecorder.Received(1).RecordAsync(Arg.Is<ConversationTurnCapture>(turn =>
            turn.UserId == UserId && turn.UserContent == "My answer" && turn.AssistantContent == null
            && !turn.UsedModel && turn.ToolCallsJson == "[]"));
        await _moderation.Received(1).CheckTextAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _blockStore.DidNotReceiveWithAnyArgs().MarkAnsweredAsync(default, default, default, default);
        await _aiIntentService.DidNotReceiveWithAnyArgs().SendWithToolsAsync(default!, default, default);
        await _operationExecutor.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, default);
    }

    [Fact]
    public async Task ConversationRecorder_BlockAnswerModeration_IncludesRecordedToolResult()
    {
        SetupUserAndPayGate();
        EnableRecording();
        _unitOfWork.PassThroughTransactions<Result<PreparedAiBlockAnswer>>();
        var conversationId = Guid.NewGuid();
        var context = Orbit.Infrastructure.Services.ConversationTurnRecorder.BuildModelContext("Reply", null, "[{\"marker\":\"recorded-tool-output\"}]", "[]");
        _conversationRecorder.LoadHistoryAsync(UserId, conversationId, Arg.Any<CancellationToken>())
            .Returns(Result.Success(new StoredConversationHistory(true, [new("user", "Hi") { ServerOwned = true },
                Orbit.Infrastructure.Services.ConversationTurnRecorder.AssistantHistory("Reply", null, context)])));
        var block = IssuedAiBlock.Create(UserId, new("choice", "When?", [new("a", "Morning"), new("b", "Evening")], []));
        _blockStore.GetAsync(block.Id, UserId, Arg.Any<CancellationToken>()).Returns(block);
        string? moderated = null;
        _moderation.CheckTextAsync(Arg.Do<string>(text => moderated = text), Arg.Any<CancellationToken>())
            .Returns(new ModerationResult(true, false, ["harassment"]));

        await CreateHandler().Handle(new(UserId, "Morning", BlockAnswer: new(block.Id, ["a"]),
            ClientContext: new(ConversationId: conversationId)), default);

        moderated.Should().Contain("recorded-tool-output");
    }

    [Fact]
    public async Task ConversationRecorder_TwoSuccessfulTools_PreservesOrderAndArguments()
    {
        SetupUserAndPayGate();
        EnableRecording();
        var first = ReadTool("read_one", new ToolResult(true));
        var second = ReadTool("read_two", new ToolResult(true));
        SetupAiResponse(new AiResponse
        {
            ToolCalls = [new AiToolCall("read_one", "one", ParseArguments("{\"value\":1}")),
                new AiToolCall("read_two", "two", ParseArguments("{\"value\":2}"))],
            ConversationContext = TestConversationContext
        });
        _aiIntentService.ContinueWithToolResultsAsync(Arg.Any<AiConversationContext>(), Arg.Any<IReadOnlyList<AiToolCallResult>>(),
            Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new AiResponse { TextMessage = "Done" }));
        ConversationTurnCapture? recorded = null;
        _conversationRecorder.RecordAsync(Arg.Do<ConversationTurnCapture>(turn => recorded = turn)).Returns(true);
        var result = await CreateHandler(first, second).Handle(new ProcessUserChatCommand(UserId, "Read both"), CancellationToken.None);
        result.IsSuccess.Should().BeTrue();
        recorded.Should().NotBeNull();
        var tools = JsonSerializer.Deserialize<ConversationToolCall[]>(recorded!.ToolCallsJson)!;
        tools.Select(tool => tool.CallId).Should().Equal("one", "two");
        tools.Select(tool => tool.Success).Should().Equal(true, true);
        tools.Select(tool => tool.Arguments.GetProperty("value").GetInt32()).Should().Equal(1, 2);
    }

    private void EnableRecording() => _featureFlagService.GetEnabledKeysForUserAsync(UserId, Arg.Any<CancellationToken>())
        .Returns(new[] { FeatureFlagKeys.AiConversationRecording });
}
