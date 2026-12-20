using FluentAssertions;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Models;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>
/// A request on habits that share no title, whose every change list is refused until the turn ends, ended with "We hit an
/// error on our side" because the server could only write a card about same-title habits (thomasluizon/orbit-tickets#2933).
/// A refused call of the model is no error of the server: the turn ends with one question that moves the request on.
/// </summary>
public partial class ProcessUserChatCommandHandlerTests
{
    [Theory]
    [InlineData("en", "Rename my Run habit to Jog and delete my Read habit",
        "I could not prepare that change yet. Which habit should I change, and what should it become?")]
    [InlineData("pt-BR", "Renomeie meu hábito Correr para Trotar e apague meu hábito Ler",
        "Ainda não consegui preparar essa alteração. Qual hábito devo alterar, e como ele deve ficar?")]
    public async Task RefusedQuestion_EveryListRefusedAsksWhichHabitAndNeverTheServerError(string language, string message, string question)
    {
        var issued = CaptureIssuedBlocks();

        var run = await RunRefusedThreeTimesAsync(_ => EmptyWaterDelete(), language, message: message);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        var answer = run.Result.Value.AiMessage!;
        answer.Should().NotContain(language == "en" ? "error on our side" : "erro do nosso lado").And.Be(question);
        issued.Should().BeEmpty("no same-title set fits the request, so the question is plain text");
        run.Result.Value.PendingOperations.Should().BeNullOrEmpty();
        run.Result.Value.Actions.Should().NotContain(action => action.Status == ActionStatus.Failed);
        (await run.Store.GetAwaitingAsync(UserId)).Should().BeEmpty();
    }
}
