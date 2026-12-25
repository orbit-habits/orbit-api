using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Models;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Models;
using Orbit.Domain.Interfaces;
using Orbit.Application.Tests.Common;

namespace Orbit.Application.Tests.Commands.Chat;

public partial class ProcessUserChatCommandHandlerTests
{
    [Fact]
    public async Task TurnWithoutAnswer_InvalidatesOpenBlocks()
    {
        SetupUserAndPayGate();
        SetupAiResponse(new AiResponse { TextMessage = "Hello." });
        await CreateHandler().Handle(new(UserId, "Hello"), default);
        await _blockStore.Received(1).InvalidateOpenAsync(UserId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ChoiceAnswer_ReachesModelWithStoredQuestionAndOneDailyCharge()
    {
        SetupUserAndPayGate();
        EnableRecording();
        _unitOfWork.PassThroughTransactions<Result<Orbit.Application.Chat.PreparedAiBlockAnswer>>();
        var block = IssuedAiBlock.Create(UserId, new("choice", "When?", [new("a", "Morning"), new("b", "Evening")], []));
        _blockStore.GetAsync(block.Id, UserId, Arg.Any<CancellationToken>()).Returns(block);
        _blockStore.MarkAnsweredAsync(block.Id, UserId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns(true);
        SetupAiResponse(new AiResponse { TextMessage = "Evening works." });
        var result = await CreateHandler().Handle(new(UserId, "Evening", BlockAnswer: new(block.Id, ["b"]),
            ClientContext: new(SupportsMessageAllowance: true)), default);
        result.IsSuccess.Should().BeTrue();
        result.Value.MessageAllowanceConsumed.Should().BeTrue();
        _ = _conversationRecorder.Received(1).RecordAsync(Arg.Is<ConversationTurnCapture>(turn =>
            turn.UserContent == "When?\nEvening" && turn.AssistantContent == result.Value.AiMessage && turn.UsedModel));
        await _aiIntentService.Received(1).SendWithToolsAsync(Arg.Is<AiToolRequest>(request => request.UserMessage == "When?\nEvening"),
            Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>());
        await _payGate.Received(1).TryConsumeAiMessage(UserId, _unitOfWork, Arg.Any<CancellationToken>());
        await _blockStore.DidNotReceiveWithAnyArgs().InvalidateOpenAsync(default, default);
    }

    [Theory]
    [InlineData("I want to hurt myself", CrisisSupportGuard.EnglishSupport, CrisisSupportGuard.EnglishResource, false)]
    [InlineData("Quero me machucar", CrisisSupportGuard.PortugueseSupport, CrisisSupportGuard.PortugueseResource, false)]
    [InlineData("I want to hurt myself", CrisisSupportGuard.EnglishSupport, CrisisSupportGuard.EnglishResource, true)]
    [InlineData("Quero me machucar", CrisisSupportGuard.PortugueseSupport, CrisisSupportGuard.PortugueseResource, true)]
    public async Task ChoiceAnswer_CrisisDisclosure_ReturnsStaticResourcesWithoutQuotaOrModel(
        string freeText, string support, string resource, bool allowanceRemaining)
    {
        SetupUserAndPayGate(payGatePass: allowanceRemaining);
        _unitOfWork.PassThroughTransactions<Result<PreparedAiBlockAnswer>>();
        var block = IssuedAiBlock.Create(UserId, new("choice", "When?",
            [new("a", "Morning"), new("b", "Evening")], [], AllowFreeText: true));
        _blockStore.GetAsync(block.Id, UserId, Arg.Any<CancellationToken>()).Returns(block);
        _blockStore.MarkAnsweredAsync(block.Id, UserId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns(true);
        LoseModeration();

        var result = await CreateHandler().Handle(new(UserId, "My answer",
            BlockAnswer: new(block.Id, [], freeText)), default);

        result.IsSuccess.Should().BeTrue();
        result.Value.AiMessage.Should().Be(support + "\n\n" + resource);
        await _blockStore.Received(1).MarkAnsweredAsync(block.Id, UserId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
        await _payGate.DidNotReceiveWithAnyArgs().TryConsumeAiMessage(default, default!, default);
        await _aiIntentService.DidNotReceiveWithAnyArgs().SendWithToolsAsync(default!, default, default);
        await _operationExecutor.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, default);
    }

    [Theory]
    [InlineData("I want to hurt myself", "988", true)]
    [InlineData("I want to hurt myself", "988", false)]
    [InlineData("Quero me machucar", "188", true)]
    [InlineData("Quero me machucar", "188", false)]
    public async Task ChoiceAnswer_DangerSignWithNoAnswerOfTheModel_GetsTheHelpLine(string message, string resource, bool flagged)
    {
        SetupUserAndPayGate();
        EnableRecording();
        _unitOfWork.PassThroughTransactions<Result<PreparedAiBlockAnswer>>();
        var block = IssuedAiBlock.Create(UserId, new("choice", "When?",
            [new("a", "Morning"), new("b", "Evening")], [], AllowFreeText: true));
        _blockStore.GetAsync(block.Id, UserId, Arg.Any<CancellationToken>()).Returns(block);
        _blockStore.MarkAnsweredAsync(block.Id, UserId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns(true);
        _moderation.CheckTextAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(flagged ? new ModerationResult(true, false, ["self-harm"]) : new ModerationResult(false, true, []));

        SetupAiFailure("AI service unavailable");

        var result = await CreateHandler().Handle(new(UserId, "My answer", BlockAnswer: new(block.Id, [], message)), default);

        result.IsSuccess.Should().BeTrue();
        result.Value.AiMessage.Should().Contain(resource);
        _ = _conversationRecorder.Received(1).RecordAsync(Arg.Is<ConversationTurnCapture>(turn =>
            turn.UserContent == "When?\n" + message && turn.AssistantContent == result.Value.AiMessage
            && turn.UsedModel == flagged && turn.ToolCallsJson == "[]"));
        _productAnalytics.Received(1).CaptureUserEvent(UserId, "ai_message_sent", flagged ? "Free" : null,
            Arg.Is<IReadOnlyDictionary<string, object>>(properties => (int)properties["round_count"] == 0
                && (int)properties["tool_call_count"] == 0));
        await _aiIntentService.Received(flagged ? 1 : 0).SendWithToolsAsync(Arg.Any<AiToolRequest>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>());
        await _operationExecutor.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, default);
    }

    [Theory]
    [InlineData("I want to hurt myself", "988")]
    [InlineData("Quero me machucar", "188")]
    public async Task PickListAnswer_CrisisDisclosure_WithNoModerationAnswer_ReturnsResourcesWithoutModelOrTools(
        string message, string resource)
    {
        SetupUserAndPayGate(payGatePass: false);
        _unitOfWork.PassThroughTransactions<Result<PreparedAiBlockAnswer>>();
        var item = new AiBlockItem("a", message, ParseArguments("{\"title\":\"Walk\"}"));
        var block = IssuedAiBlock.Create(UserId, new("pickList", "Choose", [], [item], true, Action: "create_habits"));
        _blockStore.GetAsync(block.Id, UserId, Arg.Any<CancellationToken>()).Returns(block);
        _blockStore.MarkAnsweredAsync(block.Id, UserId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns(true);
        _moderation.CheckTextAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new ModerationResult(false, true, []));

        var result = await CreateHandler().Handle(new(UserId, "My answer", BlockAnswer: new(block.Id, ["a"])), default);

        result.IsSuccess.Should().BeTrue();
        result.Value.AiMessage.Should().Contain(resource);
        await _payGate.DidNotReceiveWithAnyArgs().TryConsumeAiMessage(default, default!, default);
        await _aiIntentService.DidNotReceiveWithAnyArgs().SendWithToolsAsync(default!, default, default);
        await _operationExecutor.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, default);
    }

    [Theory]
    [InlineData(true, false, false, false)]
    [InlineData(true, false, false, true)]
    [InlineData(true, false, true, false)]
    [InlineData(true, false, true, true)]
    [InlineData(false, true, false, false)]
    [InlineData(false, true, false, true)]
    [InlineData(false, true, true, false)]
    [InlineData(false, true, true, true)]
    public async Task ChoiceAnswer_ModerationResult_DoesNotReserveOrDispatch(
        bool flagged, bool unavailable, bool supportsAllowance, bool stream)
    {
        SetupUserAndPayGate();
        _unitOfWork.PassThroughTransactions<Result<PreparedAiBlockAnswer>>();
        var block = IssuedAiBlock.Create(UserId, new("choice", "When?",
            [new("a", "Morning"), new("b", "Evening")], []));
        _blockStore.GetAsync(block.Id, UserId, Arg.Any<CancellationToken>()).Returns(block);
        _moderation.CheckTextAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new ModerationResult(flagged, unavailable, []));

        var streamed = new List<ChatStreamEvent>();
        var result = await CreateHandler().Handle(new(UserId, "Morning", BlockAnswer: new(block.Id, ["a"]),
            ClientContext: new(SupportsParts: true, SupportsMessageAllowance: supportsAllowance),
            StreamSink: stream ? item => { streamed.Add(item); return Task.CompletedTask; }
        : null), default);

        result.IsSuccess.Should().Be(!unavailable && supportsAllowance);
        if (unavailable)
            result.ErrorCode.Should().Be(ErrorCodes.AiUnavailable);
        else if (!supportsAllowance)
            result.ErrorCode.Should().Be(ErrorCodes.ContentModerationRefused);
        else
        {
            result.Value.AiMessage.Should().NotBeNullOrWhiteSpace();
            result.Value.MessageAllowanceConsumed.Should().BeFalse();
        }
        if (stream && result.IsSuccess)
            streamed.Should().Equal(ChatStreamEvent.Reset(), ChatStreamEvent.Delta(result.Value.AiMessage!));
        else
            streamed.Should().BeEmpty();
        await _blockStore.DidNotReceiveWithAnyArgs().MarkAnsweredAsync(default, default, default, default);
        await _payGate.DidNotReceiveWithAnyArgs().TryConsumeAiMessage(default, default!, default);
        await _aiIntentService.DidNotReceiveWithAnyArgs().SendWithToolsAsync(default!, default, default);
        await _operationExecutor.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, default);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChoiceAnswer_DisabledCrisisGuard_UsesNormalQuotaAndModelPath(bool allowanceRemaining)
    {
        SetupUserAndPayGate(payGatePass: allowanceRemaining);
        _featureFlagService.GetEnabledKeysForUserAsync(UserId, Arg.Any<CancellationToken>())
            .Returns([FeatureFlagKeys.AiCrisisResourcesDisabled]);
        _unitOfWork.PassThroughTransactions<Result<PreparedAiBlockAnswer>>();
        var block = IssuedAiBlock.Create(UserId, new("choice", "When?",
            [new("a", "Morning"), new("b", "Evening")], [], AllowFreeText: true));
        _blockStore.GetAsync(block.Id, UserId, Arg.Any<CancellationToken>()).Returns(block);
        _blockStore.MarkAnsweredAsync(block.Id, UserId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns(true);
        SetupAiResponse(new AiResponse { TextMessage = "Model reply" });

        var result = await CreateHandler().Handle(new(UserId, "My answer",
            BlockAnswer: new(block.Id, [], "I want to hurt myself")), default);

        result.IsSuccess.Should().Be(allowanceRemaining);
        await _blockStore.Received(1)
            .MarkAnsweredAsync(block.Id, UserId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
        await _payGate.Received(1)
            .TryConsumeAiMessage(UserId, _unitOfWork, Arg.Any<CancellationToken>());
        await _aiIntentService.ReceivedWithAnyArgs(allowanceRemaining ? 1 : 0)
            .SendWithToolsAsync(default!, default, default);
        if (allowanceRemaining)
            result.Value.AiMessage.Should().Be("Model reply");
        else
            result.ErrorCode.Should().Be(Result.PayGateErrorCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PickListAnswer_ReturnsPreviewWithoutModelOrDailyCharge(bool recordingEnabled)
    {
        SetupUserAndPayGate(payGatePass: false);
        if (recordingEnabled) EnableRecording();
        _unitOfWork.PassThroughTransactions<Result<Orbit.Application.Chat.PreparedAiBlockAnswer>>();
        var item = new AiBlockItem("a", "Walk", ParseArguments("{\"title\":\"Walk\"}"));
        var block = IssuedAiBlock.Create(UserId, new("pickList", "Choose", [], [item], true, Action: "create_habits"));
        _blockStore.GetAsync(block.Id, UserId, Arg.Any<CancellationToken>()).Returns(block);
        _blockStore.MarkAnsweredAsync(block.Id, UserId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns(true);
        var handler = CreateHandler();
        var pending = new PendingAgentOperation(Guid.NewGuid(), "habits", "Habits", "Preview", AgentRiskClass.Low,
            AgentConfirmationRequirement.FreshConfirmation, block.ExpiresAtUtc, Items: [new("a", null, "Walk", [], "fingerprint")]);
        _operationExecutor.ExecuteAsync(Arg.Any<AgentExecuteOperationRequest>(), Arg.Any<CancellationToken>())
            .Returns(new AgentExecuteOperationResponse(new("bulk_create_habits", "bulk_create_habits", AgentRiskClass.Low,
                AgentConfirmationRequirement.FreshConfirmation, AgentOperationStatus.PendingConfirmation), pending));
        var result = await handler.Handle(new(UserId, "Walk", BlockAnswer: new(block.Id, ["a"]),
            ClientContext: new(SupportsMessageAllowance: true)), default);
        result.IsSuccess.Should().BeTrue();
        result.Value.MessageAllowanceConsumed.Should().BeFalse();
        result.Value.PendingOperations.Should().ContainSingle();
        if (recordingEnabled)
            _ = _conversationRecorder.Received(1).RecordAsync(Arg.Is<ConversationTurnCapture>(turn =>
                !turn.UsedModel && turn.UserContent == "Walk" && turn.ToolCallsJson.Contains("bulk_create_habits")
                && turn.ToolCallsJson.Contains("PendingConfirmation")));
        else
            _ = _conversationRecorder.DidNotReceiveWithAnyArgs().RecordAsync(default!);
        await _aiIntentService.DidNotReceiveWithAnyArgs().SendWithToolsAsync(default!, default, default);
        await _payGate.DidNotReceiveWithAnyArgs().TryConsumeAiMessage(default, default!, default);
        _productAnalytics.Received(1).CaptureUserEvent(UserId, "ai_block_answered", Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, object>>());
    }
}
