using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

public partial class ProcessUserChatCommandHandlerTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task EvalUnmetered_OnlyResolvedFlagAllowsToolsPastRequestTokenCeiling(bool exempt, bool initialCeiling)
    {
        SetupUserAndPayGate();
        _featureFlagService.GetEnabledKeysForUserAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(exempt ? [FeatureFlagKeys.AiEvalUnmetered] : []);
        var tool = ReadTool("query_habits", new ToolResult(true));
        var handler = CreateHandler(tool);
        var response = ToolResponse(tool.Name, "read_1", "{}") with
        {
            ReportedTokenCount = initialCeiling ? AppConstants.MaxAiRequestTotalTokens + 1 : 60_000
        };
        SetupAiResponse(response);
        var continuation = ToolResponse(tool.Name, "read_2", "{}") with { ReportedTokenCount = 60_001 };
        _aiIntentService.ContinueAsync(Arg.Any<AiConversationContext>(), Arg.Any<IReadOnlyList<AiToolOutput>>(),
            Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(continuation),
                Result.Success(new AiResponse { TextMessage = "Done." }));

        var result = await handler.Handle(new ProcessUserChatCommand(UserId, "Read my habits"), default);

        result.IsSuccess.Should().BeTrue("the ceiling makes the model answer, it does not fail the turn");
        await _aiIntentService.Received(2)
            .ContinueAsync(Arg.Any<AiConversationContext>(), Arg.Any<IReadOnlyList<AiToolOutput>>(),
                Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>());
    }
}
