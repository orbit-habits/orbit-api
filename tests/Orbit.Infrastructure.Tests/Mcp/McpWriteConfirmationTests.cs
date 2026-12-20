using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Orbit.Api.Idempotency;
using Orbit.Api.Mcp;
using Orbit.Api.Mcp.Tools;
using Orbit.Application.ApiKeys.Services;
using Orbit.Application.Auth.Services;
using Orbit.Application.Behaviors;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Application.Support.Commands;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Services;
using Orbit.Infrastructure.Tests.Persistence;
using Result = Orbit.Domain.Common.Result;

namespace Orbit.Infrastructure.Tests.Mcp;

public sealed class McpWriteConfirmationTests : IDisposable
{
    private readonly SqliteOrbitDbContextFactory _factory = new();
    private readonly OrbitDbContext _db;
    private readonly IEmailService _email = Substitute.For<IEmailService>();
    private readonly ServiceProvider _services;
    private readonly IMediator _mediator;
    private readonly PendingAgentOperationStore _pending;
    private readonly AgentTargetOwnershipService _ownership;
    private readonly McpExecutorBridge _bridge;
    private readonly User _account = User.Create("Alex", "alex@example.com").Value;
    private readonly ClaimsPrincipal _principal;

    public McpWriteConfirmationTests()
    {
        _db = _factory.Context;
        _db.Users.Add(_account);
        _db.SaveChanges();
        _principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, _account.Id.ToString())], "Test"));
        var work = new UnitOfWork(_db, new DatabaseConnectionSettings());
        AgentOperationExecutor? executor = null;
        var services = new ServiceCollection().AddLogging().AddMemoryCache();
        services.AddMediatR(configuration =>
        {
            configuration.RegisterServicesFromAssemblyContaining<SendSupportCommand>();
            configuration.AddOpenBehavior(typeof(IdempotencyBehavior<,>));
        });
        _services = services
            .AddSingleton<IUnitOfWork>(work)
            .AddSingleton(_email)
            .AddSingleton<IGenericRepository<User>>(new GenericRepository<User>(_db))
            .AddSingleton<IGenericRepository<ChecklistTemplate>>(new GenericRepository<ChecklistTemplate>(_db))
            .AddSingleton<IGenericRepository<PushSubscription>>(new GenericRepository<PushSubscription>(_db))
            .AddSingleton<IIdempotencyStore>(new IdempotencyStore(_db))
            .AddTransient<IIdempotencyContext>(_ =>
            {
                var context = new DefaultHttpContext { User = _principal };
                context.Request.Headers["Idempotency-Key"] = Guid.NewGuid().ToString();
                return new HttpIdempotencyContext(new HttpContextAccessor { HttpContext = context });
            })
            .AddTransient<IAgentMutationRunner>(_ => executor!)
            .BuildServiceProvider();
        _mediator = _services.GetRequiredService<IMediator>();

        var clock = Substitute.For<TimeProvider>();
        clock.GetUtcNow().Returns(new DateTimeOffset(2026, 1, 1, 12, 30, 0, TimeSpan.Zero));
        IAiTool[] tools =
        [
            new DeleteChecklistTemplateTool(_mediator),
            new UpdateNotificationsTool(_mediator),
            new SendSupportRequestTool(_mediator, new DistributedRateLimitService(_db, clock)),
            Unexecuted<BulkUpdateHabitsTool>(),
            Unexecuted<BulkRescheduleHabitsTool>(),
            Unexecuted<BulkUpdateHabitEmojisTool>()
        ];
        var catalog = new AgentCatalogService(tools);
        var registry = new AiToolRegistry(tools);
        _pending = new PendingAgentOperationStore(_db, Options.Create(new AgentPlatformSettings()));
        _ownership = new AgentTargetOwnershipService(_db);
        var flags = Substitute.For<IFeatureFlagService>();
        flags.ResolveForUser(_account.Id).Returns([new ResolvedFeatureFlag("checklist_templates", true, null)]);
        var cache = _services.GetRequiredService<IMemoryCache>();
        var stepUp = new ApiKeyManagementAuthorization(new AppConfigService(_db, cache),
            new EmailChallengeService(ChallengeTestDatabase.For(cache).Store(TimeProvider.System)));
        var previewer = new PendingOperationChangePreviewer(new GenericRepository<Habit>(_db),
            new GenericRepository<Goal>(_db), new GenericRepository<Tag>(_db), Substitute.For<IUserDateService>(),
            registry);
        executor = new AgentOperationExecutor(catalog,
            new AgentPolicyEvaluator(_db, catalog, _pending, stepUp, flags), Substitute.For<IAgentAuditService>(),
            _ownership, stepUp, registry, previewer, _pending, work,
            NullLogger<AgentOperationExecutor>.Instance);
        _bridge = new McpExecutorBridge(new IdempotentAgentOperationExecutor(_mediator, executor, catalog, registry));
    }

    [Fact]
    public async Task DeleteChecklistTemplate_WaitsForConfirmation_ThenDeletesWithTheToken()
    {
        var template = ChecklistTemplate.Create(_account.Id, "Morning", ["Stretch"]).Value;
        _db.ChecklistTemplates.Add(template);
        await _db.SaveChangesAsync();
        var tools = new ChecklistTemplateTools(_mediator, _bridge);

        (await tools.DeleteChecklistTemplate(_principal, template.Id.ToString())).AsText()
            .Should().Contain("confirm_agent_operation_v2");
        _db.ChecklistTemplates.Should().ContainSingle();

        (await tools.DeleteChecklistTemplate(_principal, template.Id.ToString(), confirmationToken: Confirm())).AsText()
            .Should().Be($"Deleted checklist template {template.Id}.");
        _db.ChecklistTemplates.Should().BeEmpty();
    }

    [Fact]
    public async Task SubscribePush_WaitsForConfirmation_ThenRegistersWithTheToken()
    {
        var tools = new NotificationTools(_mediator, _bridge);
        const string endpoint = "https://fcm.googleapis.com/device";

        (await tools.SubscribePush(_principal, endpoint, "key", "secret")).AsText()
            .Should().Contain("confirm_agent_operation_v2");
        _db.PushSubscriptions.Should().BeEmpty();

        (await tools.SubscribePush(_principal, endpoint, "key", "secret", Confirm())).AsText()
            .Should().Be("Push subscription registered.");
        _db.PushSubscriptions.Should().ContainSingle().Which.UserId.Should().Be(_account.Id);
    }

    [Theory]
    [InlineData("update")]
    [InlineData("reschedule")]
    [InlineData("emoji")]
    public async Task BulkHabitOverwrite_WaitsForConfirmation(string kind)
    {
        var tools = new HabitTools(_mediator, Substitute.For<IUserDateService>(), _bridge);
        const string filter = """{"all":true}""";

        var result = kind switch
        {
            "update" => await tools.BulkUpdateHabits(_principal, filter, """{"title":"Read"}"""),
            "reschedule" => await tools.BulkRescheduleHabits(_principal, filter, "2026-02-01"),
            _ => await tools.BulkUpdateHabitEmojis(_principal, filter, "📚")
        };

        result.AsText().Should().Contain("confirm_agent_operation_v2");
        _db.PendingAgentOperations.Single().CapabilityId.Should().Be(AgentCapabilityIds.HabitsBulkOverwrite);
    }

    [Fact]
    public async Task SendSupportRequest_FourthCallInOneHour_ReturnsTheRateLimitRefusal()
    {
        var tools = new SupportTools(_bridge);
        for (var call = 0; call < 3; call++)
            (await tools.SendSupportRequest(_principal, "Help", $"Message {call}")).AsText().Should().Be("Support request sent.");

        (await tools.SendSupportRequest(_principal, "Help", "One more")).AsText()
            .Should().Be($"Error: {ErrorMessages.TooManyRequests.Message}");

        _email.ReceivedCalls().Should().HaveCount(3);
        _db.DistributedRateLimitBuckets.Single().PartitionKey.Should().Be($"user:{_account.Id}", "the HTTP route fills the same bucket");
    }

    [Theory]
    [InlineData("bulk_log_habits")]
    [InlineData("bulk_skip_habits")]
    [InlineData("bulk_update_habit_emojis")]
    public async Task RevisedItems_WithAForeignHabit_IsNotOwned(string operationId)
    {
        var foreign = User.Create("Other", "other@example.com").Value;
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, foreign.Id, "Read", FrequencyUnit.Day, 1,
            new DateOnly(2026, 1, 1))).Value;
        _db.Users.Add(foreign);
        _db.Habits.Add(habit);
        await _db.SaveChangesAsync();

        var reason = await _ownership.GetDenialReasonAsync(operationId, _account.Id,
            JsonSerializer.SerializeToElement(new { revised_items = new[] { new { habit_id = habit.Id } } }));

        reason.Should().Be($"target_not_owned:{operationId}:habit");
    }

    private string Confirm() =>
        _pending.Confirm(_account.Id, _db.PendingAgentOperations.AsNoTracking().Single().Id)!.ConfirmationToken;

    private static T Unexecuted<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    public void Dispose()
    {
        _services.Dispose();
        _factory.Dispose();
    }
}
