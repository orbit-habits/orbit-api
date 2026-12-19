using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Infrastructure.Tests.Controllers;

public partial class ChatControllerTests
{
    [Theory]
    [InlineData(false, "en", "Study", "Open the book")]
    [InlineData(true, "pt-BR", "Estudar", "Abrir o livro")]
    public async Task Chat_PreviousStartingStep_ReachesCommand(bool stream, string language, string goal, string step)
    {
        var previous = new StartingStep(goal, step, language);
        var context = JsonSerializer.Serialize(new AgentClientContext(PreviousStartingStep: previous), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        ModelReplies("Reply");

        if (stream)
            await Real.ProcessChatStream("...", null, null, default, clientContext: context);
        else
            await Real.ProcessChat("...", null, null, default, clientContext: context);

        await Port<IAiIntentService>().Received().SendWithToolsAsync(Arg.Is<AiToolRequest>(request =>
            request.DynamicContext!.Contains(goal) && request.DynamicContext.Contains(step)),
            Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>());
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
