using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Tools;
using Orbit.Domain.Common;
using Orbit.Domain.Models;
using Orbit.Infrastructure.AI;

namespace Orbit.Application.Tests.Commands.Chat;

public partial class ProcessUserChatCommandHandlerTests
{
    [Fact]
    public async Task ContinuationBudget_InitialDenial_DoesNotDispatchTools()
    {
        SetupUserAndPayGate();
        _aiIntentService.SendWithToolsAsync(Arg.Any<AiToolRequest>(), Arg.Any<Func<AiStreamEvent, Task>?>(),
            Arg.Any<CancellationToken>()).Returns(Result.Failure<AiResponse>(AiBudgetExceededException.Error));

        var result = await CreateHandler().Handle(new ProcessUserChatCommand(UserId, "Put icons in all habits"), default);

        result.IsFailure.Should().BeTrue();
        result.ErrorCode.Should().Be(AiBudgetExceededException.Error.Code);
        await _operationExecutor.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, default);
        await _aiIntentService.DidNotReceiveWithAnyArgs().ContinueAsync(default!, default!, default, default, default, default);
    }

    [Theory]
    [InlineData("get_habits")]
    [InlineData("suggest_breakdown")]
    [InlineData("unknown_operation")]
    public async Task ContinuationBudget_NoAuthoritativeWriteOrPreview_RemainsExplicitFailure(string operation)
    {
        SetupUserAndPayGate();
        var tool = ReadTool(operation, new ToolResult(true));
        tool.IsReadOnly.Returns(operation == "get_habits");
        var handler = operation == "unknown_operation" ? CreateHandler() : CreateHandler(tool);
        SetupAiResponse(ToolResponse(operation, "no_effects", "{}"));
        _aiIntentService.ContinueAsync(Arg.Any<AiConversationContext>(), Arg.Any<IReadOnlyList<AiToolOutput>>(),
            Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Failure<AiResponse>(AiBudgetExceededException.Error));

        var result = await handler.Handle(new ProcessUserChatCommand(UserId, "Review my habits"), default);

        result.IsFailure.Should().BeTrue();
        result.ErrorCode.Should().Be(AiBudgetExceededException.Error.Code);
        await _aiIntentService.ReceivedWithAnyArgs(1).ContinueAsync(default!, default!, default, default, default, default);
    }
}
