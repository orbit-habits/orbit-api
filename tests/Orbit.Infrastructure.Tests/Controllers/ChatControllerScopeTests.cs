using System.Linq.Expressions;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Hangfire;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;
using Orbit.Api.Authentication;
using Orbit.Api.Controllers;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.FeatureExplanations;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Application.Gamification.Services;
using Orbit.Application.Goals.Services;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Services;

namespace Orbit.Infrastructure.Tests.Controllers;

public sealed class ChatControllerScopeTests : IDisposable
{
    private const string Reply = "Private habit context";
    private readonly User _user = User.Create("Chat User", "scope@example.com").Value;
    private readonly IImageValidationService _imageValidation = Substitute.For<IImageValidationService>();
    private readonly IGenericRepository<User> _users = Substitute.For<IGenericRepository<User>>();
    private readonly IGenericRepository<Notification> _notifications = Substitute.For<IGenericRepository<Notification>>();
    private readonly IAiIntentService _model = Substitute.For<IAiIntentService>();
    private readonly IAgentOperationExecutor _executor = Substitute.For<IAgentOperationExecutor>();
    private readonly IAudioTranscriptionService _transcription = Substitute.For<IAudioTranscriptionService>();
    private readonly ServiceProvider _services;
    private Guid UserId => _user.Id;

    public ChatControllerScopeTests() => _services = BuildPipeline();

    public void Dispose() => _services.Dispose();

    public static TheoryData<string, string> DeniedCredentials => Cases(
        "", AgentScopes.CatalogRead, AgentScopes.ReadHabits, "chat_interact_extra");

    public static TheoryData<string, string> AllowedCredentials => Cases(
        "jwt", AgentScopes.ChatInteract, "CHAT_INTERACT", "read_only_chat");

    private static TheoryData<string, string> Cases(params string[] credentials)
    {
        var cases = new TheoryData<string, string>();
        foreach (var route in new[] { "chat", "stream", "records", "transcribe" })
            foreach (var credential in credentials)
            {
                cases.Add(route, credential);
                if (credential != "jwt")
                    cases.Add(route, "oauth:" + credential);
            }
        return cases;
    }

    [Theory]
    [MemberData(nameof(DeniedCredentials))]
    public async Task ChatRoute_KeyWithoutChatScope_ForbidsBeforeDispatch(string route, string credential)
    {
        var controller = await CreateControllerAsync(route, credential);

        var result = await InvokeAsync(controller, route);

        result.Should().BeOfType<ForbidResult>();
        foreach (object port in new object[] { _users, _notifications, _model, _executor, _transcription })
            port.ReceivedCalls().Should().BeEmpty();
        _imageValidation.ReceivedCalls().Should().BeEmpty();
        controller.Response.Body.Length.Should().Be(0);
        controller.Response.ContentType.Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(AllowedCredentials))]
    public async Task ChatRoute_JwtOrChatScopedKey_PreservesBehavior(string route, string credential)
    {
        var controller = await CreateControllerAsync(route, credential);

        var result = await InvokeAsync(controller, route);

        if (route == "stream")
        {
            result.Should().BeOfType<EmptyResult>();
            controller.Response.ContentType.Should().Be("text/event-stream");
            controller.Response.Body.Position = 0;
            var body = await new StreamReader(controller.Response.Body).ReadToEndAsync();
            body.Should().Contain(Reply);
        }
        else
        {
            var value = result.Should().BeOfType<OkObjectResult>().Which.Value;
            if (route == "chat")
                value.Should().BeOfType<ChatResponse>().Which.AiMessage.Should().Be(Reply);
            else if (route == "records")
                value.Should().BeOfType<RecordListCard>().Which.Items.Single().Title.Should().Be("Private notification");
            else
                value.Should().BeOfType<TranscribeAudioResponse>().Which.Text.Should().Be("Hello");
        }

        if (route is "chat" or "stream")
        {
            await _executor.Received(1).ExecuteAsync(Arg.Is<AgentExecuteOperationRequest>(request =>
                request.UserId == UserId &&
                request.AuthMethod == (credential == "jwt" ? AgentAuthMethod.Jwt
                    : credential.StartsWith("oauth:") ? AgentAuthMethod.OAuth : AgentAuthMethod.ApiKey) &&
                request.IsReadOnlyCredential == credential.EndsWith("read_only_chat")), Arg.Any<CancellationToken>());
        }
        else if (route == "records")
        {
            await _notifications.Received(1).FindAsync(Arg.Any<Expression<Func<Notification, bool>>>(),
                Arg.Any<Func<IQueryable<Notification>, IQueryable<Notification>>?>(), Arg.Any<CancellationToken>());
        }
        else
        {
            await _users.Received(1).GetByIdAsync(UserId, Arg.Any<CancellationToken>());
        }
    }

    private async Task<ChatController> CreateControllerAsync(string route, string credential)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = route switch
        {
            "chat" => "/api/chat",
            "records" => "/api/chat/records/notifications",
            _ => $"/api/chat/{route}"
        };
        context.Response.Body = new MemoryStream();
        if (credential == "jwt")
        {
            context.User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, UserId.ToString())], "Bearer"));
        }
        else
        {
            var connector = credential.StartsWith("oauth:");
            if (connector) credential = credential["oauth:".Length..];
            var scopes = credential == "" ? Array.Empty<string>()
                : new[] { credential == "read_only_chat" ? AgentScopes.ChatInteract : credential };
            var (key, rawKey) = ApiKey.Create(UserId, "Chat key", scopes,
                isReadOnly: credential is "read_only_chat" or AgentScopes.ReadHabits,
                oauthFamilyId: connector ? Guid.NewGuid() : null).Value;
            var store = Substitute.For<IApiKeyAuthenticationStore>();
            store.FindAsync(key.KeyPrefix, Arg.Any<CancellationToken>())
                .Returns(new ApiKeyAuthenticationCandidate(key, false, true, null));
            using var services = new ServiceCollection()
                .AddSingleton(Substitute.For<IApiKeyUsageTracker>())
                .AddSingleton(store)
                .AddSingleton<MemoryCache>(_ => new MemoryCache(new MemoryCacheOptions()))
                .AddSingleton(Options.Create(new AuthCacheSettings()))
                .AddSingleton<TimeProvider>(TimeProvider.System)
                .AddSingleton<AuthValidationCache>()
                .BuildServiceProvider();
            var options = Substitute.For<IOptionsMonitor<AuthenticationSchemeOptions>>();
            options.Get(Arg.Any<string>()).Returns(new AuthenticationSchemeOptions());
            var authentication = new ApiKeyAuthenticationHandler(options, NullLoggerFactory.Instance, UrlEncoder.Default, services);
            context.Request.Headers.Authorization = $"Bearer {rawKey}";
            await authentication.InitializeAsync(new AuthenticationScheme("ApiKey", "ApiKey", typeof(ApiKeyAuthenticationHandler)), context);
            var authenticated = await authentication.AuthenticateAsync();
            authenticated.Succeeded.Should().BeTrue();
            context.User = authenticated.Principal!;
        }

        return new ChatController(RealMediator.Of(_services), _imageValidation, NullLogger<ChatController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = context }
        };
    }

    private ServiceProvider BuildPipeline()
    {
        _users.GetByIdAsync(UserId, Arg.Any<CancellationToken>()).Returns(_user);
        _users.FindOneTrackedAsync(Arg.Any<Expression<Func<User, bool>>>(), Arg.Any<Func<IQueryable<User>, IQueryable<User>>?>(),
            Arg.Any<CancellationToken>()).Returns(_user);
        _notifications.FindAsync(Arg.Any<Expression<Func<Notification, bool>>>(),
            Arg.Any<Func<IQueryable<Notification>, IQueryable<Notification>>?>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<IQueryable<Notification>, IQueryable<Notification>>>()(Enumerable.Range(1, 11)
                .Select(_ => Notification.Create(UserId, "Private notification", "Private habit")).AsQueryable()).ToList());
        var inbox = Substitute.For<INotificationInboxAggregateReader>();
        inbox.ReadAsync(UserId, Arg.Any<CancellationToken>()).Returns(new NotificationInboxAggregate(1, 11, "revision"));
        _transcription.TranscribeAsync(Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success("Hello"));
        using var arguments = JsonDocument.Parse("""{"feature_key":"streaks"}""");
        var toolCall = new AiToolCall("describe_feature", "feature", arguments.RootElement.Clone());
        _model.SendWithToolsAsync(Arg.Any<AiToolRequest>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new AiResponse { ToolCalls = [toolCall], ConversationContext = new AiConversationContext() }));
        _model.ContinueAsync(Arg.Any<AiConversationContext>(), Arg.Any<IReadOnlyList<AiToolOutput>>(),
            Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new AiResponse { TextMessage = Reply }));
        _executor.ExecuteAsync(Arg.Any<AgentExecuteOperationRequest>(), Arg.Any<CancellationToken>())
            .Returns(new AgentExecuteOperationResponse(new AgentOperationResult("describe_feature", "describe_feature",
                AgentRiskClass.Low, AgentConfirmationRequirement.None, AgentOperationStatus.Succeeded)));
        var config = Substitute.For<IAppConfigService>();
        config.GetAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(call => call.ArgAt<int>(1));
        var work = Substitute.For<IUnitOfWork>();
        work.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task>>()(call.Arg<CancellationToken>()));
        var dates = Substitute.For<IUserDateService>();
        dates.GetUserTodayAsync(UserId, Arg.Any<CancellationToken>()).Returns(new DateOnly(2026, 4, 3));
        IAiTool[] tools = [new DescribeFeatureTool(new FeatureExplanationService(), new AppSurfaceCatalog())];
        return RealMediator.Create(ports => ports
            .AddSingleton(_users)
            .AddSingleton(_notifications)
            .AddSingleton(_model)
            .AddSingleton(_executor)
            .AddSingleton(_transcription)
            .AddSingleton(inbox)
            .AddSingleton(config)
            .AddSingleton(work)
            .AddSingleton(new AiToolRegistry(tools))
            .AddSingleton<IAgentCatalogService>(new AgentCatalogService(tools))
            .AddSingleton(ModerationTestDouble.Clean())
            .AddSingleton(Substitute.For<IGenericRepository<Habit>>())
            .AddSingleton(Substitute.For<IGenericRepository<HabitLog>>())
            .AddSingleton(Substitute.For<IGenericRepository<Goal>>())
            .AddSingleton(Substitute.For<IGenericRepository<Tag>>())
            .AddSingleton(Substitute.For<IGenericRepository<ChecklistTemplate>>())
            .AddSingleton(Substitute.For<IGenericRepository<UserAchievement>>())
            .AddSingleton(Substitute.For<IGenericRepository<XpAwardLog>>())
            .AddSingleton(Substitute.For<IFoundingAchievementReader>())
            .AddSingleton(Substitute.For<IFeatureFlagService>())
            .AddSingleton(dates)
            .AddSingleton(Substitute.For<IUserStreakService>())
            .AddSingleton(Substitute.For<IPendingClarificationStore>())
            .AddSingleton(Substitute.For<IPendingAgentOperationStore>())
            .AddSingleton(Substitute.For<IIssuedAiBlockStore>())
            .AddSingleton(Substitute.For<IHabitScheduleLogReader>())
            .AddSingleton(Substitute.For<IProductAnalytics>())
            .AddSingleton(Substitute.For<IBackgroundJobClient>())
            .AddSingleton<IPayGateService, PayGateService>()
            .AddSingleton<IGoalProgressReadSyncer, GoalProgressReadSyncer>()
            .AddSingleton<IGamificationService, GamificationService>()
            .AddSingleton<IXpAwarder, XpAwarder>()
            .AddSingleton<HabitScheduleSnapshotStore>()
            .AddSingleton<GamificationRepositories>()
            .AddSingleton<ChatDataDependencies>()
            .AddSingleton<ChatAiDependencies>()
            .AddSingleton<ChatExecutionDependencies>());
    }

    private Task<IActionResult> InvokeAsync(ChatController controller, string route) => route switch
    {
        "chat" => controller.ProcessChat("Hello", null, null, CancellationToken.None),
        "stream" => controller.ProcessChatStream("Hello", null, null, CancellationToken.None),
        "records" => controller.GetRecordListPage("notifications",
            RecordListCursor.Create(UserId, "notifications", RecordListCardBuilder.PageSize), CancellationToken.None),
        "transcribe" => controller.Transcribe(new FormFile(new MemoryStream([1, 2, 3]), 0, 3, "audio", "clip.webm"), CancellationToken.None),
        _ => throw new ArgumentOutOfRangeException(nameof(route))
    };
}
