using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.Core;
using Orbit.Api.Controllers;
using Orbit.Api.Extensions;
using Orbit.Api.Hosting;
using Orbit.Api.Idempotency;
using Orbit.Api.Middleware;
using Orbit.Api.RateLimiting;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Models;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using FluentValidation;
using Microsoft.Extensions.Caching.Memory;
using Orbit.Application.Profile.Commands;
using Orbit.Domain.Events;
using Orbit.Infrastructure.Configuration;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Tests.Persistence;

namespace Orbit.Infrastructure.Tests.Controllers;

public sealed class ChatTurnStreamTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [Fact]
    public async Task IndependentScopes_ReadPersistedTurnWhileAnotherReaderIsActive()
    {
        var userId = Guid.NewGuid();
        using var services = RealTurns(userId);
        var store = services.Provider.GetRequiredService<IChatTurnStore>();
        var command = new ProcessUserChatCommand(userId, "Hello");
        var candidate = ChatTurn.Create(userId, ChatTurnIdentity.HashKey("active-reader"),
            ChatTurnIdentity.Fingerprint(command), DateTime.UtcNow.AddMinutes(5));
        (await store.ClaimAsync(candidate, default)).Claimed.Should().BeTrue();
        await using var lookup = services.Provider.CreateAsyncScope();
        var turnId = await lookup.ServiceProvider.GetRequiredService<OrbitDbContext>().ChatTurns.AsNoTracking()
            .Where(turn => turn.UserId == userId).Select(turn => turn.Id).SingleAsync();
        await using var scope = services.Provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrbitDbContext>();
        await using var reader = db.Users.AsNoTracking().AsAsyncEnumerable().GetAsyncEnumerator();
        (await reader.MoveNextAsync()).Should().BeTrue();
        reader.Current.Id.Should().Be(userId);

        var persisted = await store.ReadAsync(userId, turnId, default);

        persisted.Id.Should().Be(turnId);
        persisted.UserId.Should().Be(userId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadOrComplete_OtherUsersTurn_ThrowsAndLeavesTurnUnchanged(bool complete)
    {
        var owner = Guid.NewGuid();
        using var services = RealTurns(owner);
        var store = services.Provider.GetRequiredService<IChatTurnStore>();
        var candidate = ChatTurn.Create(owner, ChatTurnIdentity.HashKey("private-turn"), new string('f', 64), DateTime.UtcNow.AddMinutes(1));
        await store.ClaimAsync(candidate, default);
        var attacker = Guid.NewGuid();
        Func<Task> call = () => complete ? store.CompleteAsync(attacker, candidate.Id, "foreign response", default)
            : store.ReadAsync(attacker, candidate.Id, default);
        await call.Should().ThrowAsync<InvalidOperationException>();
        (await store.ReadAsync(owner, candidate.Id, default)).TerminalEvent.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LostAcknowledgement_ConcurrentRetryAndReplay_PersistAndChargeOnce(bool cancelledWrite)
    {
        var userId = Guid.NewGuid();
        using var services = RealTurns(userId);
        var model = Model(services);
        services.Provider.GetRequiredService<IAppConfigService>().GetAsync(AppConfigKeys.FreeAiMessagesPerDay,
            AppConstants.DefaultFreeAiMessages, Arg.Any<CancellationToken>()).Returns(1);
        await using (var setup = services.Provider.CreateAsyncScope())
        {
            var db = setup.ServiceProvider.GetRequiredService<OrbitDbContext>();
            (await db.Users.SingleAsync()).StartTrial(DateTime.UtcNow.AddDays(-1));
            await db.SaveChangesAsync();
        }
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executions = 0;
        ModelReturns(model, async call =>
        {
            Interlocked.Increment(ref executions);
            received.TrySetResult();
            await finish.Task.WaitAsync(call.Arg<CancellationToken>());
            await call.Arg<Func<AiStreamEvent, Task>>()(AiStreamEvent.Delta("Reply"));
            return Text("Reply");
        });
        var first = CreateController(services, userId, "same-key", new BrokenStream(cancelledWrite));
        var original = first.ProcessChatStream("Hello", null, null, CancellationToken.None);
        await Task.WhenAny(original, received.Task).WaitAsync(TimeSpan.FromSeconds(5));
        if (original.IsCompleted)
            await original;
        await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = CreateController(services, userId, "same-key");
        var retry = second.ProcessChatStream("Hello", null, null, CancellationToken.None);
        await Task.Yield();
        retry.IsCompleted.Should().BeFalse();
        finish.TrySetResult();
        await Task.WhenAll(original, retry).WaitAsync(TimeSpan.FromSeconds(5));
        var replay = CreateController(services, userId, "same-key");
        await replay.ProcessChatStream("Hello", null, null, CancellationToken.None);

        executions.Should().Be(1);
        await using var read = services.Provider.CreateAsyncScope();
        var context = read.ServiceProvider.GetRequiredService<OrbitDbContext>();
        (await context.ChatTurns.CountAsync()).Should().Be(1);
        (await context.Users.SingleAsync()).AiMessagesUsedToday.Should().Be(1);
        var events = Events(second);
        events[0].GetProperty("type").GetString().Should().Be("started");
        events[0].GetProperty("state").GetString().Should().Be("running");
        events[0].GetProperty("replayed").GetBoolean().Should().BeTrue();
        Events(replay)[0].GetProperty("state").GetString().Should().Be("completed");
        Events(replay)[1].GetRawText().Should().Be(events[1].GetRawText());
        events[1].GetRawText().Should().Be((await context.ChatTurns.SingleAsync()).TerminalEvent);
        output.WriteLine("Joined acknowledgement: " + events[0].GetRawText());
        output.WriteLine("Completed replay acknowledgement: " + Events(replay)[0].GetRawText());
        output.WriteLine("Persisted terminal event: " + events[1].GetRawText());

        var exhausted = CreateController(services, userId, "next-key");
        await exhausted.ProcessChatStream("Next message", null, null, default,
            clientContext: "{\"locale\":\"en\"}");
        var denied = Events(exhausted).Last();
        denied.GetProperty("type").GetString().Should().Be("error");
        denied.GetProperty("code").GetString().Should().Be(Result.PayGateErrorCode);
        denied.GetProperty("error").GetString().Should().Be(
            "You've reached your daily AI message limit (1).");
        var deniedReplay = CreateController(services, userId, "next-key");
        await deniedReplay.ProcessChatStream("Next message", null, null, default,
            clientContext: "{\"locale\":\"en\"}");
        Events(deniedReplay).Last().GetRawText().Should().Be(denied.GetRawText());
        executions.Should().Be(1);
        await context.Entry(await context.Users.SingleAsync()).ReloadAsync();
        (await context.Users.SingleAsync()).AiMessagesUsedToday.Should().Be(1);
    }

    [Fact]
    public async Task ResetAccount_SameKeyCannotReplayErasedResponse()
    {
        var userId = Guid.NewGuid();
        using var services = RealTurns(userId);
        var model = Model(services);
        ModelReturns(model, Text("Private response before reset"), Text("Response after reset"));
        var original = CreateController(services, userId, "erased-key");
        await original.ProcessChatStream("Hello", null, null, default);
        var originalTurnId = Events(original)[0].GetProperty("turnId").GetGuid();

        await using (var scope = services.Provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrbitDbContext>();
            using var cache = new MemoryCache(new MemoryCacheOptions());
            var dates = Substitute.For<IUserDateService>();
            dates.GetUserTodayAsync(userId, Arg.Any<CancellationToken>()).Returns(new DateOnly(2026, 1, 1));
            var reset = new ResetAccountCommandHandler(new GenericRepository<User>(db),
                new AccountResetRepository(db, Substitute.For<IAccountEventCollector>()),
                new UnitOfWork(db, new DatabaseConnectionSettings()), dates, cache, NSubstitute.Substitute.For<Orbit.Application.Connections.INotionConnectionService>(), NSubstitute.Substitute.For<Orbit.Domain.Interfaces.IGoogleTokenService>());
            (await reset.Handle(new ResetAccountCommand(userId), default)).IsSuccess.Should().BeTrue();
        }

        var retry = CreateController(services, userId, "erased-key");
        await retry.ProcessChatStream("Hello", null, null, default);

        Events(retry)[0].GetProperty("turnId").GetGuid().Should().NotBe(originalTurnId);
        Events(retry)[0].GetProperty("replayed").GetBoolean().Should().BeFalse();
        Events(retry).Last().GetRawText().Should().NotContain("Private response before reset")
            .And.Contain("Response after reset");
        await ModelCalled(model, 2);
    }

    [Fact]
    public async Task ConflictingPayload_IsRejectedBeforeAcknowledgement()
    {
        var userId = Guid.NewGuid();
        using var services = RealTurns(userId);
        var model = Model(services);
        ModelReturns(model, Text("Reply"));
        await CreateController(services, userId, "key").ProcessChatStream("Hello", null, null, CancellationToken.None);
        var conflict = CreateController(services, userId, "key");

        var result = await conflict.ProcessChatStream("Changed", null, null, CancellationToken.None);

        result.Should().BeOfType<ConflictObjectResult>();
        conflict.Response.Body.Length.Should().Be(0);
        await ModelCalled(model, 1);
    }

    [Fact]
    public async Task ImageBytes_AreReplayedAndConflictsRejected()
    {
        var userId = Guid.NewGuid();
        using var services = RealTurns(userId);
        var model = Model(services);
        ModelReturns(model, Text("Reply"));
        var stream = services.Provider.GetRequiredService<ChatTurnStream>();
        var image = new ProcessUserChatCommand(userId, "Image", [1, 2, 3], "image/png");
        await stream.RunAsync(image, CreateController(services, userId, "image").HttpContext, "image", default);
        await stream.RunAsync(image, CreateController(services, userId, "image").HttpContext, "image", default);
        var conflict = await stream.RunAsync(image with { ImageData = [4] },
            CreateController(services, userId, "image").HttpContext, "image", default);
        conflict.Should().BeOfType<ConflictObjectResult>();
        await ModelCalled(model, 1);
    }

    [Fact]
    public async Task BlockAnswer_ReplaysFinalWithoutDispatchingOrChargingAgain()
    {
        var userId = Guid.NewGuid();
        using var services = RealTurns(userId);
        var model = Model(services);
        ModelReturns(model, Text("Answer accepted"));
        var block = IssuedAiBlock.Create(userId, new("choice", "When?", [new("a", "Morning"), new("b", "Evening")], []));
        await using var scope = services.Provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IIssuedAiBlockStore>().AddAsync(block, default);
        var answer = JsonSerializer.Serialize(new AiBlockAnswer(block.Id, ["a"]));
        var first = CreateController(services, userId, "answer");
        await first.ProcessChatStream("Answer", null, null, default, blockAnswer: answer);
        var replay = CreateController(services, userId, "answer");
        await replay.ProcessChatStream("Answer", null, null, default, blockAnswer: answer);
        Events(replay).Last().GetRawText().Should().Be(Events(first).Last().GetRawText());
        var conflict = await CreateController(services, userId, "answer").ProcessChatStream("Answer", null, null,
            default, blockAnswer: JsonSerializer.Serialize(new AiBlockAnswer(Guid.NewGuid(), ["other"])));
        conflict.Should().BeOfType<ConflictObjectResult>();
        await model.Received(1).SendWithToolsAsync(Arg.Any<AiToolRequest>(), null, Arg.Any<CancellationToken>());
        var db = scope.ServiceProvider.GetRequiredService<OrbitDbContext>();
        (await db.IssuedAiBlocks.AsNoTracking().SingleAsync()).ResponseJson.Should().Contain("Answer accepted");
        (await db.Users.AsNoTracking().SingleAsync()).AiMessagesUsedToday.Should().Be(1);
    }

    /// <summary>
    /// The turn answers with a preview that renames the second of two "Water" habits, for a client without the entity
    /// detail flag. A retry with the same key returns the stored final event, so it holds the same detail when the
    /// account has one "Water" less.
    /// </summary>
    [Fact]
    public async Task RetryWithTheSameKey_ReturnsTheSameFinalEventWithTheSameTitleDetail()
    {
        var userId = Guid.NewGuid();
        using var services = new ChatTurnStreamTestServices(userId,
            pipeline => pipeline.AddChatTurnPipeline().AddScoped<IAiTool, UpdateHabitTool>());
        var model = Model(services);
        var morning = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, userId, "Morning", FrequencyUnit.Day, 1,
            new DateOnly(2026, 4, 3), Position: 1)).Value;
        var waters = Enumerable.Range(1, 2).Select(position => Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, userId,
            "Water", FrequencyUnit.Day, 1, new DateOnly(2026, 4, 3), ParentHabitId: morning.Id, Position: position)).Value).ToList();
        await using var scope = services.Provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrbitDbContext>();
        db.Habits.AddRange([morning, .. waters]);
        await db.SaveChangesAsync();
        var item = new PendingOperationItem(waters[1].Id.ToString(), waters[1].Id, "Water",
            [new PendingOperationChange(waters[1].Id, "Water", "title", "Water", "Agua", "text")], "state");
        var preview = new PendingAgentOperation(Guid.NewGuid(), "update_habit", "Update habit", "Update habit", AgentRiskClass.Low,
            AgentConfirmationRequirement.FreshConfirmation, DateTime.UtcNow.AddMinutes(10), Items: [item]);
        services.Provider.GetRequiredService<IAgentOperationExecutor>()
            .ExecuteAsync(Arg.Any<AgentExecuteOperationRequest>(), Arg.Any<CancellationToken>())
            .Returns(new AgentExecuteOperationResponse(new AgentOperationResult("update_habit", "update_habit", AgentRiskClass.Low,
                AgentConfirmationRequirement.FreshConfirmation, AgentOperationStatus.PendingConfirmation),
                PendingOperation: preview));
        using var arguments = JsonDocument.Parse($$"""{"habit_id":"{{waters[1].Id}}","title":"Agua"}""");
        var held = new PendingAgentOperationExecution(preview.Id, "update_habit", "update_habit", arguments.RootElement.Clone(),
            AgentExecutionSurface.Chat, AgentConfirmationRequirement.FreshConfirmation);
        var store = services.Provider.GetRequiredService<IPendingAgentOperationStore>();
        store.GetExecutionAsync(userId, preview.Id, Arg.Any<CancellationToken>()).Returns(held);
        store.GetExecutionsAsync(userId, Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, PendingAgentOperationExecution> { [preview.Id] = held });
        ModelReturns(model, Result.Success(new AiResponse
        {
            ToolCalls = [new AiToolCall("update_habit", "rename", arguments.RootElement.Clone())],
            ConversationContext = new AiConversationContext()
        }));
        model.ContinueAsync(Arg.Any<AiConversationContext>(), Arg.Any<IReadOnlyList<AiToolOutput>>(),
            Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>()).Returns(Text("Review the change."));
        var client = JsonSerializer.Serialize(new { locale = "en" });

        var first = CreateController(services, userId, "same-title");
        await first.ProcessChatStream("Rename my second Water to Agua", null, null, default, clientContext: client);
        db.Habits.Remove(waters[0]);
        await db.SaveChangesAsync();
        var retry = CreateController(services, userId, "same-title");
        await retry.ProcessChatStream("Rename my second Water to Agua", null, null, default, clientContext: client);

        var final = Events(first).Last();
        final.GetProperty("type").GetString().Should().Be("final");
        var response = final.GetProperty("response");
        response.GetProperty("pendingOperations")[0].GetProperty("items")[0].GetProperty("entityName").GetString()
            .Should().Be("Water (Morning, 2 of 2)");
        response.GetProperty("aiMessage").GetString().Should().EndWith("\n\n- Water (Morning, 2 of 2) → Agua");
        Events(retry).Last().GetRawText().Should().Be(final.GetRawText());
        await ModelCalled(model, 1);
    }

    [Fact]
    public async Task TurnOfAnotherDevice_WhileAReplyStreams_WaitsForThatReplyThenAnswers()
    {
        var userId = Guid.NewGuid();
        using var services = RealTurns(userId);
        var held = 0;
        var limits = services.Provider.GetRequiredService<IDistributedRateLimitService>();
        limits.TryAcquireLeaseAsync(ConcurrentChatLimitFilter.PolicyName, $"user:{userId}", AppConstants.MaxConcurrentChatRequestsPerUser,
                Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(_ => new DistributedRateLimitDecision(Interlocked.CompareExchange(ref held, 1, 0) == 0, 1, 1, DateTime.UtcNow.AddMinutes(5)));
        limits.ReleaseLeaseAsync(ConcurrentChatLimitFilter.PolicyName, $"user:{userId}", Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(_ => { Interlocked.Exchange(ref held, 0); return Task.CompletedTask; });
        var model = Model(services);
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new List<string>();
        ModelReturns(model, async call =>
        {
            var message = call.Arg<AiToolRequest>().UserMessage.Contains("Plan my morning", StringComparison.Ordinal) ? "Plan my morning" : "Beta two";
            lock (order) order.Add(message);
            if (message == "Plan my morning")
            {
                firstEntered.TrySetResult();
                await finishFirst.Task.WaitAsync(call.Arg<CancellationToken>());
            }
            return Text($"Answer to {message}");
        });

        var phone = CreateController(services, userId, "phone-turn");
        var phoneTurn = phone.ProcessChatStream("Plan my morning", null, null, default);
        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var browser = CreateController(services, userId, "browser-turn");
        var browserTurn = browser.ProcessChatStream("Beta two", null, null, default);
        await Task.Delay(TimeSpan.FromMilliseconds(600));

        browserTurn.IsCompleted.Should().BeFalse("the second turn waits while the first reply streams");
        finishFirst.TrySetResult();
        await Task.WhenAll(phoneTurn, browserTurn).WaitAsync(TimeSpan.FromSeconds(10));

        var answered = Events(browser).Last();
        answered.GetProperty("type").GetString().Should().Be("final", answered.GetRawText());
        answered.GetProperty("response").GetProperty("aiMessage").GetString().Should().Contain("Answer to Beta two");
        Events(phone).Last().GetProperty("type").GetString().Should().Be("final");
        order.Should().Equal("Plan my morning", "Beta two");
        held.Should().Be(0);
    }

    [Fact]
    public async Task DisconnectDuringExecution_DoesNotCancelTurn()
    {
        var userId = Guid.NewGuid();
        using var services = RealTurns(userId);
        var model = Model(services);
        using var disconnect = new CancellationTokenSource();
        ModelReturns(model, async call =>
        {
            await disconnect.CancelAsync();
            call.Arg<CancellationToken>().IsCancellationRequested.Should().BeFalse();
            await call.Arg<Func<AiStreamEvent, Task>>()(AiStreamEvent.Delta("Reply"));
            return Text("Reply");
        });
        await CreateController(services, userId, "key").ProcessChatStream("Hello", null, null, disconnect.Token);
        var retry = CreateController(services, userId, "key");
        await retry.ProcessChatStream("Hello", null, null, default);

        Events(retry).Last().GetProperty("type").GetString().Should().Be("final");
        await ModelCalled(model, 1);
    }

    [Theory]
    [InlineData("en", "The reply was interrupted, and some changes may already be saved. Check your habits before you ask again, so nothing happens twice.")]
    [InlineData("pt-BR", "A resposta foi interrompida e algumas alterações podem já ter sido aplicadas. Confira seus hábitos antes de pedir de novo, para não repetir nada.")]
    public async Task AbandonedReservation_ExpiredKeyNeverExecutesAgain(string locale, string expectedError)
    {
        var userId = Guid.NewGuid();
        using var services = RealTurns(userId);
        var model = Model(services);
        var command = new ProcessUserChatCommand(userId, "Hello", ClientContext: new(Locale: locale));
        var candidate = ChatTurn.Create(userId, ChatTurnIdentity.HashKey("abandoned"),
            ChatTurnIdentity.Fingerprint(command), DateTime.UtcNow.AddSeconds(-1));
        await services.Provider.GetRequiredService<IChatTurnStore>().ClaimAsync(candidate, default);
        var controller = CreateController(services, userId, "abandoned");

        await services.Provider.GetRequiredService<ChatTurnStream>()
            .RunAsync(command, controller.HttpContext, "abandoned", default);

        Events(controller).Last().GetProperty("code").GetString().Should().Be("CHAT_TURN_INTERRUPTED");
        Events(controller).Last().GetProperty("error").GetString().Should().Be(expectedError);
        await using var lookup = services.Provider.CreateAsyncScope();
        var turnId = await lookup.ServiceProvider.GetRequiredService<OrbitDbContext>().ChatTurns.AsNoTracking()
            .Where(turn => turn.UserId == userId).Select(turn => turn.Id).SingleAsync();
        Events(controller).Last().GetProperty("turnId").GetGuid().Should().Be(turnId);
        await ModelCalled(model, 0);
    }

    [Fact]
    public async Task DrainExpiry_StoresInterruptedOutcome_AndNeverRedispatches()
    {
        var userId = Guid.NewGuid();
        using var services = RealTurns(userId);
        var model = Model(services);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ModelReturns(model, async call =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
            return Text("Reply");
        });
        var controller = CreateController(services, userId, "shutdown");
        var drain = services.Provider.GetRequiredService<ShutdownDrain>();
        var middleware = new ShutdownDrainMiddleware(async _ =>
            await controller.ProcessChatStream("Hello", null, null, controller.HttpContext.RequestAborted));
        var request = middleware.InvokeAsync(controller.HttpContext, drain);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        services.Provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<ShutdownDrainOptions>>()
            .Value.Timeout = TimeSpan.FromMilliseconds(100);

        await drain.StoppingAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
        await request;
        var retry = CreateController(services, userId, "shutdown");
        await retry.ProcessChatStream("Hello", null, null, default);

        Events(retry).Last().GetProperty("code").GetString().Should().Be("CHAT_TURN_INTERRUPTED");
        await ModelCalled(model, 1);
    }

    [Theory]
    [InlineData("pt-BR", false, "result", "A IA não está respondendo agora. Tente de novo em instantes.")]
    [InlineData("pt-BR", true, "result", "A IA não está respondendo agora. Tente de novo em instantes.")]
    [InlineData("en", false, "result", "The AI is not answering right now. Try again in a moment.")]
    [InlineData("en", true, "result", "The AI is not answering right now. Try again in a moment.")]
    [InlineData("pt-BR", false, "exception", "A IA não está respondendo agora. Tente de novo em instantes.")]
    [InlineData("pt-BR", true, "exception", "A IA não está respondendo agora. Tente de novo em instantes.")]
    [InlineData("pt-BR", false, "validation", "Alguns dados precisam de ajuste antes de salvarmos isto.")]
    [InlineData("pt-BR", true, "validation", "Alguns dados precisam de ajuste antes de salvarmos isto.")]
    public async Task StreamFailures_UseRequestLocale(string locale, bool idempotent, string failure, string expectedError)
    {
        var userId = Guid.NewGuid();
        using var services = RealTurns(userId);
        var model = Model(services);
        ModelReturns(model, _ => failure switch
        {
            "exception" => throw new InvalidOperationException("Internal failure"),
            "validation" => throw new ValidationException("Internal validation detail"),
            _ => Task.FromResult(Result.Failure<AiResponse>(ErrorMessages.AiUnavailable))
        });
        var controller = CreateController(services, userId, "locale-key");
        if (!idempotent) controller.Request.Headers.Remove("Idempotency-Key");
        controller.Request.Headers.AcceptLanguage = locale == "en" ? "pt-BR" : "en";

        await controller.ProcessChatStream("Hello", null, null, default,
            clientContext: JsonSerializer.Serialize(new { locale }));

        var terminal = Events(controller).Last();
        var code = failure == "validation" ? ErrorCodes.ValidationError : ErrorCodes.AiUnavailable;
        terminal.GetProperty("error").GetString().Should().Be(expectedError);
        terminal.GetProperty("code").GetString().Should().Be(code);
    }

    private static ChatTurnStreamTestServices RealTurns(Guid userId) =>
        new(userId, services => services.AddChatTurnPipeline());

    private static IAiIntentService Model(ChatTurnStreamTestServices services) =>
        services.Provider.GetRequiredService<IAiIntentService>();

    private static Result<AiResponse> Text(string text) => Result.Success(new AiResponse { TextMessage = text });

    private static void ModelReturns(IAiIntentService model, Result<AiResponse> first, params Result<AiResponse>[] next) =>
        model.SendWithToolsAsync(Arg.Any<AiToolRequest>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(first, next);

    private static void ModelReturns(IAiIntentService model, Func<CallInfo, Task<Result<AiResponse>>> reply) =>
        model.SendWithToolsAsync(Arg.Any<AiToolRequest>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(reply);

    private static Task ModelCalled(IAiIntentService model, int times) =>
        model.Received(times).SendWithToolsAsync(Arg.Any<AiToolRequest>(), Arg.Any<Func<AiStreamEvent, Task>?>(),
            Arg.Any<CancellationToken>());

    internal static ChatController CreateController(ChatTurnStreamTestServices services, Guid userId, string key, Stream? body = null,
        IImageValidationService? images = null)
    {
        var http = new DefaultHttpContext
        {
            RequestServices = services.CreateRequestScope(),
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString())], "Test"))
        };
        http.Request.Headers["Idempotency-Key"] = key;
        http.Response.Body = body ?? new MemoryStream();
        return new ChatController(http.RequestServices.GetRequiredService<IMediator>(), images ?? Substitute.For<IImageValidationService>(), NullLogger<ChatController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
    }

    internal static JsonElement[] Events(ChatController controller) => Encoding.UTF8
        .GetString(((MemoryStream)controller.Response.Body).ToArray()).Split('\n')
        .Where(line => line.StartsWith("data: ", StringComparison.Ordinal))
        .Select(line => JsonSerializer.Deserialize<JsonElement>(line[6..])).ToArray();

    private sealed class BrokenStream(bool cancelled) : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException(cancelled ? new OperationCanceledException("Acknowledgement lost")
                : new IOException("Acknowledgement lost"));
    }
}

internal sealed class ChatTurnStreamTestServices : IDisposable
{
    private readonly SqliteOrbitDbContextFactory _database = new(
        Path.Combine(Path.GetTempPath(), $"orbit-chat-stream-{Guid.NewGuid():N}.db"));
    private readonly List<IServiceScope> _requests = [];
    internal ServiceProvider Provider { get; }

    internal ChatTurnStreamTestServices(IMediator mediator, Guid userId)
        : this(userId, services => services.AddSingleton(mediator))
    {
    }

    internal ChatTurnStreamTestServices(Guid userId, Action<IServiceCollection> pipeline)
    {
        var user = User.Create("Chat User", "chat@example.com").Value;
        _database.Context.Entry(user).Property(value => value.Id).CurrentValue = userId;
        _database.Context.Users.Add(user);
        _database.Context.SaveChanges();
        var limits = Substitute.For<IDistributedRateLimitService>();
        limits.TryAcquireLeaseAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(new DistributedRateLimitDecision(true, 1, 1, DateTime.UtcNow.AddMinutes(5)));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Substitute.For<IHostApplicationLifetime>());
        services.AddOrbitShutdownDrain();
        pipeline(services);
        services.AddSingleton(limits);
        services.AddScoped(_ => _database.CreateContext());
        services.AddSingleton<IChatTurnStore, ChatTurnStore>();
        services.AddScoped<ChatTurnStream>();
        Provider = services.BuildServiceProvider();
    }

    internal IServiceProvider CreateRequestScope()
    {
        var scope = Provider.CreateScope();
        _requests.Add(scope);
        return scope.ServiceProvider;
    }

    public void Dispose()
    {
        _requests.ForEach(scope => scope.Dispose());
        Provider.Dispose();
        _database.Dispose();
    }
}
