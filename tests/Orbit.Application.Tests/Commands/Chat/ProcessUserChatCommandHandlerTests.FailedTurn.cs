using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>
/// On an account without <c>ai_change_plan</c>, a turn with a failed write ends with a person error or a server error,
/// and never asks the person to send the same message again (thomasluizon/orbit-tickets#2877).
/// </summary>
public partial class ProcessUserChatCommandHandlerTests
{
    private const string OwnerTrashMessage =
        "Esqueci de te falar ... lixeiro aqui passa de segunda .. quarta e sexta .. final da tarde\n"
        + "Reciclável .. quinta . Final da tarde\n"
        + "Vizinha passou isso aí pra mim, cria os hábitos semanais nos dias corretos pra tirar o lixo";

    private const string TrashHabitArguments =
        """{"title":"Tirar o lixo","frequency_unit":"Week","frequency_quantity":3,"days":["Monday","Wednesday","Friday"],"due_time":"17:00"}""";

    private const string RecyclingHabitArguments =
        """{"title":"Tirar o reciclável","frequency_unit":"Day","frequency_quantity":1,"days":["Thursday"],"due_time":"17:00"}""";

    [Theory]
    [InlineData("en", EnglishServerErrorMessage)]
    [InlineData("pt-BR", PortugueseServerErrorMessage)]
    public async Task FailedTurn_AWeeklyCallRefusedTwiceIsAnErrorOnOurSide(string language, string expected)
    {
        SetupFailedTurn(language);
        var dispatched = new List<AgentExecuteOperationRequest>();
        var handler = CreateHandler(RecoveryCreateHabitTool());
        RefuseWrites(dispatched, DomainErrors.DaysRequireQuantityOne.Code, repairable: true);
        SetupAiResponse(ToolResponse("create_habit", "weekly", TrashHabitArguments));
        QueueCorrection(ParseArguments(TrashHabitArguments));

        var result = await handler.Handle(new ProcessUserChatCommand(UserId, OwnerTrashMessage), default);

        dispatched.Should().HaveCount(2);
        result.Value.AiMessage.Should().Be(expected);
        result.Value.Actions.Should().NotBeEmpty().And.OnlyContain(action => action.Error == expected);
    }

    [Theory]
    [InlineData("en", Refusal.Final, "DAYS_REQUIRE_QUANTITY_ONE", EnglishServerErrorMessage)]
    [InlineData("pt-BR", Refusal.Final, "DAYS_REQUIRE_QUANTITY_ONE", PortugueseServerErrorMessage)]
    [InlineData("en", Refusal.Twice, "DAYS_REQUIRE_QUANTITY_ONE", EnglishServerErrorMessage)]
    [InlineData("pt-BR", Refusal.Twice, "DAYS_REQUIRE_QUANTITY_ONE", PortugueseServerErrorMessage)]
    [InlineData("en", Refusal.RetryNeverAnswers, "DAYS_REQUIRE_QUANTITY_ONE", EnglishServerErrorMessage)]
    [InlineData("pt-BR", Refusal.RetryNeverAnswers, "DAYS_REQUIRE_QUANTITY_ONE", PortugueseServerErrorMessage)]
    [InlineData("en", Refusal.Final, "VALIDATION_REMINDER_TIME_LIMIT",
        "A habit can have at most 10 reminder times. Nothing is waiting for your approval yet.")]
    [InlineData("pt-BR", Refusal.Final, "VALIDATION_REMINDER_TIME_LIMIT",
        "Um hábito pode ter no máximo 10 horários de lembrete. Por enquanto, nada está esperando a sua aprovação.")]
    public async Task FailedTurn_ARefusedWriteBesideASavedOneEndsAsAPersonOrServerError(
        string language, Refusal refusal, string code, string expected)
    {
        var result = await RunSavedAndRefusedWritesAsync(language, code, refusal);

        result.Actions.Should().ContainSingle(action => action.Status == ActionStatus.Success);
        result.Actions.Should().ContainSingle(action => action.Status == ActionStatus.Failed)
            .Which.Error.Should().Be(expected);
        result.AiMessage.Should().Be(expected);
    }

    [Theory]
    [InlineData("en", EnglishServerErrorMessage)]
    [InlineData("pt-BR", PortugueseServerErrorMessage)]
    public async Task FailedTurn_AClientThatReadsPartsGetsTheAnswerBesideTheSavedCard(string language, string expected)
    {
        _featureFlagService.GetEnabledKeysForUserAsync(UserId, Arg.Any<CancellationToken>())
            .Returns([FeatureFlagKeys.AiBlockFirst]);

        var result = await RunSavedAndRefusedWritesAsync(language, DomainErrors.DaysRequireQuantityOne.Code,
            Refusal.Final, new AgentClientContext(SupportsParts: true));

        result.Parts!.OfType<ChatTextPart>().Should().ContainSingle().Which.Text.Should().Be(expected);
        result.AiMessage.Should().Be(expected);
    }

    [Theory]
    [InlineData("en", "We hit an error on our side. Your earlier changes are still waiting for your approval. Please try again later.")]
    [InlineData("pt-BR", "Tivemos um erro do nosso lado. As alterações anteriores continuam esperando a sua aprovação. Tente de novo mais tarde.")]
    public async Task FailedTurn_AnEarlierPreviewThatStillWaitsIsNamedInTheAnswer(string language, string expected)
    {
        var earlier = Guid.NewGuid();
        _pendingOperationStore.GetOpenIdsAsync(UserId, Arg.Any<CancellationToken>()).Returns([earlier]);
        _pendingOperationStore.IsAwaitingConfirmation(UserId, earlier).Returns(true);

        var result = await RunSavedAndRefusedWritesAsync(language, DomainErrors.DaysRequireQuantityOne.Code, Refusal.Final);

        result.AiMessage.Should().Be(expected);
    }

    [Theory]
    [InlineData("en", EnglishServerErrorMessage)]
    [InlineData("pt-BR", PortugueseServerErrorMessage)]
    public async Task FailedTurn_APlanThatCannotContinueIsAnErrorOnOurSide(string language, string expected)
    {
        SetupFailedTurn(language);
        SetupAiResponse(new AiResponse { ToolCalls = [new("present_plan", "plan", ParseArguments("{}"))] });

        var result = await CreateHandler().Handle(new ProcessUserChatCommand(UserId, OwnerTrashMessage), default);

        result.Value.AiMessage.Should().Be(expected);
    }

    private void SetupFailedTurn(string language)
    {
        var user = User.Create("Alex", "alex@example.com").Value;
        user.SetLanguage(language);
        SetupUserAndPayGate(user);
    }

    /// <summary>
    /// The executor saves a habit sent as frequency unit Day and refuses every other write with <paramref name="code"/>.
    /// A <paramref name="repairable"/> refusal gives the model one retry.
    /// </summary>
    private void RefuseWrites(List<AgentExecuteOperationRequest> dispatched, string code, bool repairable) =>
        _operationExecutor.ExecuteAsync(Arg.Any<AgentExecuteOperationRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var request = call.Arg<AgentExecuteOperationRequest>();
                dispatched.Add(request);
                if (request.Arguments.GetProperty("frequency_unit").GetString() == "Day")
                    return RecoveryOperationResponse(request, AgentOperationStatus.Succeeded);
                var failed = RecoveryOperationResponse(request, AgentOperationStatus.Failed);
                failed = failed with { Operation = failed.Operation with { ErrorCode = code } };
                return repairable ? new RepairableArgumentResponse(failed) : failed;
            });

    private async Task<ChatResponse> RunSavedAndRefusedWritesAsync(string language, string code, Refusal refusal,
        AgentClientContext? client = null)
    {
        SetupFailedTurn(language);
        var dispatched = new List<AgentExecuteOperationRequest>();
        var handler = CreateHandler(RecoveryCreateHabitTool());
        RefuseWrites(dispatched, code, repairable: refusal != Refusal.Final);
        SetupAiResponse(new AiResponse
        {
            ToolCalls = [new("create_habit", "recycling", ParseArguments(RecyclingHabitArguments)),
                new("create_habit", "trash", ParseArguments(TrashHabitArguments))],
            ConversationContext = TestConversationContext
        });
        QueueCorrection(ParseArguments(TrashHabitArguments));
        if (refusal == Refusal.RetryNeverAnswers)
            _aiIntentService.ContinueWithToolResultsAsync(Arg.Any<AiConversationContext>(),
                    Arg.Any<IReadOnlyList<AiToolCallResult>>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
                .Returns(Result.Failure<AiResponse>("The model did not answer.", ErrorCodes.AiEmptyResponse));

        var result = await handler.Handle(
            new ProcessUserChatCommand(UserId, OwnerTrashMessage, ClientContext: client), default);

        dispatched.Should().HaveCount(refusal == Refusal.Twice ? 3 : 2);
        return result.Value;
    }

    public enum Refusal
    {
        Final,
        Twice,
        RetryNeverAnswers
    }
}
