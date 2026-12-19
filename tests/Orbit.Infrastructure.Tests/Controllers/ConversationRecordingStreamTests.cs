using System.Text.Json;
using System.Security.Claims;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Orbit.Api.Controllers;
using Orbit.Application.Chat;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Tests.Persistence;

namespace Orbit.Infrastructure.Tests.Controllers;

public class ConversationRecordingStreamTests
{
    [Fact]
    public async Task Stream_RecorderThrows_DoesNotEmitSuccessfulFinalEvent()
    {
        using var database = new SqliteOrbitDbContextFactory();
        var user = User.Create("Person", "stream@example.com").Value;
        database.Context.Users.Add(user);
        await database.Context.SaveChangesAsync();
        var recorder = Substitute.For<IConversationTurnRecorder>();
        recorder.RecordAsync(Arg.Any<ConversationTurnCapture>()).Returns(Task.FromException<bool>(new InvalidOperationException("Forced failure")));
        await using var services = new ServiceCollection().AddChatTurnPipeline()
            .AddSingleton(database.Context).AddSingleton(recorder).BuildServiceProvider();
        services.GetRequiredService<IFeatureFlagService>().GetEnabledKeysForUserAsync(user.Id, Arg.Any<CancellationToken>())
            .Returns(new[] { FeatureFlagKeys.AiConversationRecording });
        services.GetRequiredService<IAiIntentService>()
            .SendWithToolsAsync(Arg.Any<AiToolRequest>(), Arg.Any<Func<AiStreamEvent, Task>>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                await call.Arg<Func<AiStreamEvent, Task>>()(AiStreamEvent.Delta("Your reply"));
                return Result.Success(new AiResponse { TextMessage = "Your reply" });
            });
        using var body = new MemoryStream();
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user.Id.ToString())], "Test"))
        };
        http.Response.Body = body;
        var controller = new ChatController(services.GetRequiredService<IMediator>(), Substitute.For<IImageValidationService>(), NullLogger<ChatController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
        await controller.ProcessChatStream("Hello", null, null, CancellationToken.None);
        body.Position = 0;
        var stream = await new StreamReader(body).ReadToEndAsync();
        var events = stream.Split('\n').Where(line => line.StartsWith("data: ", StringComparison.Ordinal))
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line[6..])).ToArray();
        events.Select(item => item.GetProperty("type").GetString()).Should().Contain("delta").And.NotContain("final");
        _ = recorder.Received(1).RecordAsync(Arg.Any<ConversationTurnCapture>());
    }
}
