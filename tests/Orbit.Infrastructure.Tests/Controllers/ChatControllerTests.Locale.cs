using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Orbit.Api.Middleware;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Infrastructure.Tests.Controllers;

public partial class ChatControllerTests
{
    [Theory]
    [InlineData(false, "pt-BR", "en", null, null)]
    [InlineData(true, "pt-BR", "en", null, null)]
    [InlineData(false, "en-US", "pt-BR", null, null)]
    [InlineData(true, "pt-BR;q=0.5,en;q=1", "pt-BR", null, null)]
    [InlineData(false, "*", "pt-BR", "{\"supportsParts\":true}", null)]
    [InlineData(true, "*", "en", "{\"supportsParts\":true}", null)]
    [InlineData(false, "pt-BR", "pt-BR", "{\"locale\":\"en\",\"supportsParts\":true}", "en")]
    [InlineData(true, "en", "en", "{\"locale\":\"pt-BR\",\"supportsParts\":true}", "pt-BR")]
    public async Task Chat_RequestLocalePreservesProfileFallback(
        bool stream, string header, string profile, string? context, string? expected)
    {
        Db.Users.Single().SetLanguage(profile);
        Db.SaveChanges();
        _controller.Request.Headers.AcceptLanguage = header;
        ModelReplies("Reply");

        bool hasParts;
        if (stream)
        {
            await _controller.ProcessChatStream("Hello", null, null, default, clientContext: context);
            var response = ChatTurnStreamTests.Events(_controller).Last().GetProperty("response");
            hasParts = response.TryGetProperty("parts", out var parts) && parts.ValueKind != JsonValueKind.Null;
        }
        else
        {
            var result = await _controller.ProcessChat("Hello", null, null, default, clientContext: context);
            hasParts = result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<ChatResponse>()
                .Which.Parts is not null;
        }

        hasParts.Should().Be(context is not null);
        await Port<IAiIntentService>().Received(1).SendWithToolsAsync(Arg.Is<AiToolRequest>(request =>
                request.AccountContext!.Contains(HabitModelInstructions.TitleLanguage(expected ?? profile))),
            Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>());
        ChatErrorLocalization.PreferredLocale(_controller.HttpContext).Should().Be(expected);
    }
}
