using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Tools;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>
/// A failed read says that the fault is ours and to try again later. A read that the Pro plan gates is the person's to
/// settle, so it never says that (thomasluizon/orbit-tickets#2877).
/// </summary>
public partial class ProcessUserChatCommandHandlerTests
{
    [Theory]
    [InlineData("en", false, "We hit an error on our side. Please try again later.")]
    [InlineData("pt-BR", false, "Tivemos um erro do nosso lado. Tente de novo mais tarde.")]
    [InlineData("en", true, "We hit an error on our side. Please try again later.")]
    [InlineData("pt-BR", true, "Tivemos um erro do nosso lado. Tente de novo mais tarde.")]
    public async Task FailedRead_AFailureOfOursSaysToTryAgainLater(string language, bool composition, string expected)
    {
        var result = await RunFailedRetrospectiveAsync(language, composition);

        result.AiMessage.Should().Be(expected);
    }

    [Theory]
    [InlineData("en", "This is a Pro feature.")]
    [InlineData("pt-BR", "Este é um recurso Pro.")]
    public async Task FailedRead_AProGateOfTheQueryNamesThePlan(string language, string expected)
    {
        var result = await RunFailedRetrospectiveAsync(language, composition: true,
            ("Retrospective is a Pro feature.", Result.PayGateErrorCode));

        result.AiMessage.Should().Be(expected);
    }

    [Theory]
    [InlineData("plan_required:Pro", "This is a Pro feature.")]
    [InlineData("feature_plan_required:ai_retrospective:Pro", "This is a Pro feature.")]
    [InlineData("feature_disabled:ai_retrospective", "We hit an error on our side. Please try again later.")]
    public async Task FailedRead_APolicyDenialNamesThePlanOnlyWhenThePlanCausedIt(string reason, string expected)
    {
        var result = await RunFailedRetrospectiveAsync("en", composition: true, (reason, null));

        result.AiMessage.Should().Be(expected);
    }

    /// <summary>A <paramref name="denial"/> is the operation that the executor denies before or after the tool runs.</summary>
    private async Task<ChatResponse> RunFailedRetrospectiveAsync(string language, bool composition,
        (string Reason, string? ErrorCode)? denial = null)
    {
        var user = User.Create("Alex", "alex@example.com").Value;
        user.SetLanguage(language);
        SetupUserAndPayGate(user);
        if (composition)
            EnableComposition();
        var handler = CreateHandler(ReadTool("get_retrospective", new ToolResult(false, Error: "offline")));
        if (denial is { } denied)
            _operationExecutor.ExecuteAsync(Arg.Any<AgentExecuteOperationRequest>(), Arg.Any<CancellationToken>())
                .Returns(new AgentExecuteOperationResponse(new AgentOperationResult("get_retrospective",
                    "get_retrospective", AgentRiskClass.Low, AgentConfirmationRequirement.None,
                    AgentOperationStatus.Denied, PolicyReason: denied.Reason, ErrorCode: denied.ErrorCode, Access: "read")));
        SetupAiResponse(ToolResponse("get_retrospective", "read", "{}"));
        ContinueWithReadDirective("Your month went well.");

        var result = await handler.Handle(new ProcessUserChatCommand(UserId, "How did my month go?",
            ClientContext: composition ? new AgentClientContext(SupportsParts: true) : null), default);

        result.IsSuccess.Should().BeTrue();
        return result.Value;
    }
}
