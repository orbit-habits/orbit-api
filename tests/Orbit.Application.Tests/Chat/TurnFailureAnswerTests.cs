using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>
/// The owner got "send it again" for a turn that held nothing (thomasluizon/orbit-tickets#2877), and the same message
/// gave the same result. The person now reads what to change, or that the fault is ours.
/// </summary>
public partial class ProcessUserChatCommandHandlerTests
{
    private void RefuseExternalChange(string? code) => _operationExecutor.ExecuteAsync(
            Arg.Is<AgentExecuteOperationRequest>(request => request.OperationId == ExternalTool), Arg.Any<CancellationToken>())
        .Returns(new AgentExecuteOperationResponse(new AgentOperationResult(ExternalTool, ExternalTool, AgentRiskClass.Low,
            AgentConfirmationRequirement.FreshConfirmation, AgentOperationStatus.Failed, PolicyReason: "Raw refusal.",
            ErrorCode: code, Access: "write")));

    private static AiResponse RefusedList(string id) => ChangeList(null, true, ExternalChange(id, "refused"));

    [Theory]
    [InlineData("en", null, "We hit an error on our side, so nothing is waiting for your approval. Please try again later.")]
    [InlineData("pt-BR", null, "Tivemos um erro do nosso lado, então nada ficou esperando a sua aprovação. Tente de novo mais tarde.")]
    [InlineData("en", "INTERNAL_SERVER_ERROR", "We hit an error on our side, so nothing is waiting for your approval. Please try again later.")]
    public async Task TurnFailure_AServerFailureIsAnErrorOnOurSide(string language, string? code, string expected)
    {
        var run = await RunChangeListAsync(language, _ => RefusedList("first"), _ => [RefusedList("second")],
            (_, _) => RefuseExternalChange(code));

        run.Result.Value.AiMessage.Should().Be(expected);
        (await run.Store.GetAwaitingAsync(UserId)).Should().BeEmpty();
    }

    /// <summary>
    /// A write that the rules refuse is a refused call of the model, not a failure of the server, so the person reads one
    /// question that moves the request on (thomasluizon/orbit-tickets#2933).
    /// </summary>
    [Theory]
    [InlineData("en", "I could not prepare that change yet. Which habit should I change, and what should it become?")]
    [InlineData("pt-BR", "Ainda não consegui preparar essa alteração. Qual hábito devo alterar, e como ele deve ficar?")]
    public async Task TurnFailure_ARefusedCallEndsWithOneQuestionAndNoServerError(string language, string expected)
    {
        var run = await RunChangeListAsync(language, _ => RefusedList("first"), _ => [RefusedList("second")],
            (_, _) => RefuseExternalChange(DomainErrors.DaysRequireQuantityOne.Code));

        run.Result.Value.AiMessage.Should().Be(expected);
        (await run.Store.GetAwaitingAsync(UserId)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("en", "A habit holds 10 reminder times. Remove one to add another. Nothing is waiting for your approval yet.")]
    [InlineData("pt-BR", "Um hábito guarda 10 horários de lembrete. Remova um para adicionar outro. Por enquanto, nada está esperando a sua aprovação.")]
    public async Task TurnFailure_AReminderLimitThatTheModelCannotSettleSaysWhatToChange(string language, string expected)
    {
        var run = await RunChangeListAsync(language, _ => RefusedList("first"), _ => [RefusedList("second")],
            (_, _) => RefuseExternalChange(DomainErrors.MaxReminderTimes.Code));

        run.Result.Value.AiMessage.Should().Be(expected);
    }

    [Theory]
    [InlineData(false, "A habit can have at most 10 reminder times. Nothing is waiting for your approval yet.")]
    [InlineData(true, "Um hábito pode ter no máximo 10 horários de lembrete. Por enquanto, nada está esperando a sua aprovação.")]
    public void TurnFailure_ALimitCopyWithNoFinalPeriodEndsItsSentence(bool isPortuguese, string expected) =>
        TurnFailureAnswer.Answer([ValidationErrorCodes.ReminderTimeLimit], keepsEarlier: false, isPortuguese)
            .Should().Be(expected);

    [Fact]
    public void TurnFailure_EachPersonLimitHasItsOwnCopyInBothLanguages()
    {
        foreach (var code in TurnFailureAnswer.PersonCodes)
            foreach (var isPortuguese in new[] { false, true })
                TurnFailureAnswer.Answer([code], keepsEarlier: false, isPortuguese).Should().NotContain("{")
                    .And.NotBe(TurnFailureAnswer.Answer([], keepsEarlier: false, isPortuguese), code);
    }

    [Theory]
    [InlineData(false, "A habit holds 10 reminder times. Remove one to add another. Your earlier changes are still waiting for your approval.")]
    [InlineData(true, "We hit an error on our side. Your earlier changes are still waiting for your approval. Please try again later.")]
    public void TurnFailure_AServerFailureBesideALimitIsAnErrorOnOurSide(bool alsoServer, string expected)
    {
        string?[] codes = [DomainErrors.MaxReminderTimes.Code, DomainErrors.MaxReminderTimes.Code];

        TurnFailureAnswer.Answer(alsoServer ? [.. codes, null] : codes, keepsEarlier: true, isPortuguese: false)
            .Should().Be(expected);
    }
}
