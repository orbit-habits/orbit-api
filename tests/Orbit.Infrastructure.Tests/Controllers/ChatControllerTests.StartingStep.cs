using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using Orbit.Application.Chat.Commands;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Infrastructure.Tests.Controllers;

public partial class ChatControllerTests
{
    [Theory]
    [InlineData(false, "en", "Study", "Open the book")]
    [InlineData(true, "pt-BR", "Estudar", "Abrir o livro")]
    public async Task Chat_PreviousStartingStepOfAnInstalledApp_IsAccepted(bool stream, string language, string goal, string step)
    {
        var previous = new StartingStep(goal, step, language);
        var context = JsonSerializer.Serialize(new AgentClientContext(PreviousStartingStep: previous), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        ModelReplies("Reply");

        var response = stream
            ? await Real.ProcessChatStream("...", null, null, default, clientContext: context)
            : await Real.ProcessChat("...", null, null, default, clientContext: context);

        if (stream) response.Should().BeOfType<EmptyResult>();
        else response.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<ChatResponse>().Which.AiMessage.Should().Be("Reply");
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"goal\":\"Study\",\"step\":\"\",\"language\":\"en\"}")]
    [InlineData("{\"goal\":\"Study\",\"step\":\"Open\\nRead\",\"language\":\"en\"}")]
    [InlineData("{\"goal\":\"Study\",\"step\":\"Open\",\"language\":\"es\"}")]
    public async Task Chat_InvalidPreviousStartingStep_ReturnsBadRequest(string previous)
    {
        var context = "{\"previousStartingStep\":" + previous + "}";

        var response = await Real.ProcessChat("...", null, null, default, clientContext: context);

        response.Should().BeOfType<BadRequestObjectResult>();
        Port<IAiIntentService>().ReceivedCalls().Should().BeEmpty();
    }
}
