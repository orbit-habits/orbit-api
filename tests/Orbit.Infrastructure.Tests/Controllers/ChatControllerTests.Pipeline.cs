using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Orbit.Api.Controllers;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Domain.Common;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Infrastructure.Tests.Controllers;

public partial class ChatControllerTests : IDisposable
{
    private ChatTurnStreamTestServices? _turns;
    private ChatController? _real;

    /// <summary>The controller of the signed-in user over the real MediatR pipeline. Only ports are substitutes.</summary>
    private ChatController Real => _real ??= CreateReal();

    private T Port<T>() where T : notnull
    {
        _ = Real;
        return _turns!.Provider.GetRequiredService<T>();
    }

    private ChatController CreateReal()
    {
        _turns = new ChatTurnStreamTestServices(UserId, services => services.AddChatTurnPipeline()
            .AddSingleton(Substitute.For<IReadQueryTokenService>())
            .AddSingleton(Substitute.For<IHabitRankingReader>())
            .AddSingleton(Substitute.For<IHabitRankingTokenService>())
            .AddSingleton(Substitute.For<IHabitDraftGenerator>())
            .AddSingleton(Substitute.For<IAudioTranscriptionService>())
            .AddScoped<ReadBlockFactory>()
            .AddScoped<HabitSuggestionService>()
            .AddScoped<SameTitleDetailWriter>()
            .AddScoped<IAiTool, QueryHabitsTool>());
        var controller = ChatTurnStreamTests.CreateController(_turns, UserId, "unused", images: _imageValidation);
        controller.HttpContext.Request.Headers.Remove("Idempotency-Key");
        return controller;
    }

    private void ModelReplies(string text) =>
        Port<IAiIntentService>().SendWithToolsAsync(Arg.Any<AiToolRequest>(), Arg.Any<Func<AiStreamEvent, Task>?>(),
            Arg.Any<CancellationToken>()).Returns(Result.Success(new AiResponse { TextMessage = text }));

    private void GivenReadTicket(string token, string tool, string kind, object arguments)
    {
        var tokens = Port<IReadQueryTokenService>();
        tokens.Read(token, UserId).Returns(new ReadQueryTicket(UserId, Guid.NewGuid(), tool,
            JsonSerializer.SerializeToElement(arguments), kind, "revision", DateTime.UtcNow.AddMinutes(5)));
        tokens.Issue(Arg.Any<ReadQueryTicket>()).Returns("refreshed-token");
    }

    private void ExecutorReturns(AgentOperationStatus status, object? payload = null, string? errorCode = null) =>
        Port<IAgentOperationExecutor>().ExecuteAsync(Arg.Any<AgentExecuteOperationRequest>(), Arg.Any<CancellationToken>())
            .Returns(new AgentExecuteOperationResponse(new AgentOperationResult("operation", "operation", AgentRiskClass.Low,
                AgentConfirmationRequirement.None, status, Payload: payload, ErrorCode: errorCode)));

    private Task ExecutorReceived(int times, Predicate<AgentExecuteOperationRequest> expected) =>
        Port<IAgentOperationExecutor>().Received(times).ExecuteAsync(
            Arg.Is<AgentExecuteOperationRequest>(request => expected(request)), Arg.Any<CancellationToken>());

    public void Dispose() => _turns?.Dispose();
}
