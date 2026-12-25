using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Hangfire;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Configuration;
using NSubstitute;
using Orbit.Api.Controllers;
using Orbit.Api.Extensions;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Validators;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Events;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Tests.Persistence;

namespace Orbit.Infrastructure.Tests.Controllers;

public class PendingOperationExecuteCostTests
{
    private const int CommandCeiling = 52;
    private const int SqliteChangeSetCeiling = 62;
    private const int SqliteBulkLogReadCeiling = 47;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAccountChanges_ReadsTheDatabaseAsOftenAsOnePreview(bool isCurrent)
    {
        var user = User.Create("Eval", "eval@example.com").Value;
        var userId = user.Id;
        var counter = new CountingDbCommandInterceptor();
        using var database = new SqliteOrbitDbContextFactory(counter);
        var habits = Enumerable.Range(0, 6).Select(_ => Habit.Create(
            new HabitCreateParams(HabitSchedule.Recurring, userId, "Water", FrequencyUnit.Day, 1, new(2026, 12, 17))).Value).ToArray();
        database.Context.Users.Add(user);
        database.Context.Habits.AddRange(habits);
        await database.Context.SaveChangesAsync();
        var previewer = new PendingOperationChangePreviewer(new GenericRepository<Habit>(database.Context),
            new GenericRepository<Goal>(database.Context), new GenericRepository<Tag>(database.Context),
            Substitute.For<IUserDateService>(), new AiToolRegistry([]));
        var members = new List<PendingAgentOperationExecution>
        {
            await MemberAsync("bulk_delete_habits", new { habit_ids = habits.Take(2).Select(habit => habit.Id) }),
            await MemberAsync("bulk_update_habits",
                new { items = habits.Skip(2).Select(habit => new { habit_id = habit.Id, updates = new { title = "Water - 1.18L" } }) })
        };
        var arguments = AccountChangeSet.BuildArguments(members);
        counter.Reset();
        var preview = (await previewer.PreviewAsync(userId, AccountChangeSet.OperationName, arguments)).Value!;
        var onePreview = counter.CommandCount;
        var id = Guid.NewGuid();
        var store = Substitute.For<IPendingAgentOperationStore>();
        store.GetExecutionAsync(userId, id, Arg.Any<CancellationToken>()).Returns(new PendingAgentOperationExecution(id, AccountChangeSet.CapabilityId,
            AccountChangeSet.OperationName, arguments, AgentExecutionSurface.Chat,
            AgentConfirmationRequirement.FreshConfirmation,
            PreviewFingerprint: isCurrent ? preview.PreviewFingerprint : "changed"));
        store.ConfirmAsync(userId, id).Returns(new PendingAgentOperationConfirmation(id, "agc_token", DateTime.UtcNow.AddMinutes(5)));
        var executor = Substitute.For<IAgentOperationExecutor>();
        executor.ExecuteAsync(Arg.Any<AgentExecuteOperationRequest>(), Arg.Any<CancellationToken>())
            .Returns(new AgentExecuteOperationResponse(new AgentOperationResult(AccountChangeSet.OperationName,
                AccountChangeSet.OperationName, AgentRiskClass.Low, AgentConfirmationRequirement.FreshConfirmation,
                AgentOperationStatus.Succeeded)));
        var controller = new AiController(Substitute.For<IAgentCatalogService>(), Substitute.For<IAgentPolicyEvaluator>(),
            new AgentPendingStores(store, Substitute.For<IPendingClarificationStore>()),
            Substitute.For<IAgentStepUpService>(), Substitute.For<IAgentAuditService>(), executor,
            new PendingOperationRevisionService(store, previewer, new RevisePendingOperationRequestValidator(),
                new AiToolRegistry([])),
            new ResolveClarificationRequestValidator(), SameTitleDetailWriters.NoHabits())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString())], "Test"))
                }
            }
        };
        counter.Reset();

        var result = await controller.ExecutePendingOperation(id, new("agc_token"), default);

        result.Should().BeOfType(isCurrent ? typeof(OkObjectResult) : typeof(ConflictObjectResult));
        onePreview.Should().BePositive();
        counter.CommandCount.Should().Be(onePreview);

        async Task<PendingAgentOperationExecution> MemberAsync(string operationId, object values)
        {
            var json = JsonSerializer.SerializeToElement(values);
            var member = (await previewer.PreviewAsync(userId, operationId, json)).Value!;
            return new(Guid.NewGuid(), operationId, operationId, json, AgentExecutionSurface.Chat,
                AgentConfirmationRequirement.FreshConfirmation, PreviewFingerprint: member.PreviewFingerprint);
        }
    }

    [Theory]
    [InlineData("Staging", true)]
    [InlineData("Production", false)]
    public void LogSettings_WriteTheFastExecuteLineOnStagingOnly(string environment, bool written)
    {
        var settings = new ConfigurationBuilder().SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json").AddJsonFile($"appsettings.{environment}.json").Build();
        using var factory = LoggerFactory.Create(logging => logging.AddConfiguration(settings.GetSection("Logging")).AddConsole());

        factory.CreateLogger<AiController>().IsEnabled(LogLevel.Debug).Should().Be(written);
    }

    [Fact]
    public async Task ExecuteAccountChanges_WithOffersAndRecording_PreviewsOnceAndStaysUnderCommandBudget()
    {
        var counter = new CountingDbCommandInterceptor();
        var previews = new List<string>();
        using var database = new SqliteOrbitDbContextFactory(counter);
        await using var provider = BuildSqliteServices(database, previews);
        var clientContext = new AgentClientContext("web", "en", ConversationId: Guid.NewGuid(), SupportsParts: true,
            SupportsPendingOperationChanges: true, SupportsProactiveOffers: true,
            SupportsPendingOperationPlacement: true, SupportsPendingOperationEntityDetail: true);
        ApprovedSet approval;
        await using (var setup = provider.CreateAsyncScope())
        {
            var db = setup.ServiceProvider.GetRequiredService<OrbitDbContext>();
            (await db.AppFeatureFlags.SingleAsync(item => item.Key == FeatureFlagKeys.AiConversationRecording)).SetEnabled(true);
            await db.SaveChangesAsync();
            approval = await ApproveTwoDeletesAndFourRenamesAsync(setup.ServiceProvider, clientContext);
        }

        await using var scope = provider.CreateAsyncScope();
        var controller = ActivatorUtilities.CreateInstance<AiController>(scope.ServiceProvider);
        controller.ControllerContext = SignedIn(approval.UserId);
        counter.Reset();
        previews.Clear();

        var result = await controller.ExecutePendingOperation(approval.PendingOperationId,
            new(approval.Token, clientContext), default);

        var response = result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<AgentExecuteOperationResponse>().Subject;
        response.Operation.Status.Should().Be(AgentOperationStatus.Succeeded, response.Operation.PolicyReason);
        previews.Should().Equal([AccountChangeSet.OperationName, "bulk_delete_habits", "bulk_update_habits"]);
        counter.CommandCount.Should().BeLessThanOrEqualTo(SqliteChangeSetCeiling);
        var remaining = await database.CreateContext().Habits.AsNoTracking().Where(habit => habit.UserId == approval.UserId).ToListAsync();
        remaining.Select(habit => habit.Title).Should().BeEquivalentTo(
            ["Water", "Water - 1.18L", "Water - 1.18L", "Water - 1.18L", "Water - 1.18L"]);
    }

    [Fact]
    public async Task ExecuteBulkLog_EightyNewHabits_StaysUnderReadCommandBudget()
    {
        var counter = new CountingDbCommandInterceptor();
        var previews = new List<string>();
        using var database = new SqliteOrbitDbContextFactory(counter);
        await using var provider = BuildSqliteServices(database, previews);
        var clientContext = new AgentClientContext("web", "en", ConversationId: Guid.NewGuid(), SupportsParts: true,
            SupportsPendingOperationChanges: true, SupportsProactiveOffers: true);
        Guid userId;
        Guid pendingId;
        string token;
        await using (var setup = provider.CreateAsyncScope())
        {
            var services = setup.ServiceProvider;
            var db = services.GetRequiredService<OrbitDbContext>();
            (await db.AppFeatureFlags.SingleAsync(item => item.Key == FeatureFlagKeys.AiConversationRecording)).SetEnabled(true);
            var user = User.Create("Eval", "eval@example.com").Value;
            user.StartTrial(DateTime.UtcNow.AddDays(7));
            var today = await services.GetRequiredService<IUserDateService>().GetUserTodayAsync(user.Id, default);
            var habits = Enumerable.Range(0, 80).Select(index => Habit.Create(new HabitCreateParams(
                HabitSchedule.Recurring, user.Id, $"Habit {index}", FrequencyUnit.Day, 1, today)).Value).ToArray();
            db.Users.Add(user);
            db.Habits.AddRange(habits);
            await db.SaveChangesAsync();
            userId = user.Id;
            var held = await services.GetRequiredService<IAgentOperationExecutor>().ExecuteAsync(new(userId,
                "bulk_log_habits", JsonSerializer.SerializeToElement(new { habit_ids = habits.Select(habit => habit.Id) }),
                AgentExecutionSurface.Chat, AgentAuthMethod.Jwt, ClientContext: clientContext));
            pendingId = held.PendingOperation!.Id;
            token = services.GetRequiredService<IPendingAgentOperationStore>().Confirm(userId, pendingId)!.ConfirmationToken;
        }

        await using var scope = provider.CreateAsyncScope();
        var controller = ActivatorUtilities.CreateInstance<AiController>(scope.ServiceProvider);
        controller.ControllerContext = SignedIn(userId);
        counter.Reset();
        previews.Clear();

        var result = await controller.ExecutePendingOperation(pendingId, new(token, clientContext), default);

        var response = result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<AgentExecuteOperationResponse>().Subject;
        response.Operation.Status.Should().Be(AgentOperationStatus.Succeeded, response.Operation.PolicyReason);
        previews.Should().Equal(["bulk_log_habits", "bulk_log_habits"],
            "the route checks the preview once and the executor rechecks it once against races");
        var readCommands = counter.Commands.Count(command =>
            command.Sql.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase));
        readCommands.Should().BeLessThanOrEqualTo(SqliteBulkLogReadCeiling);
        (await database.CreateContext().HabitLogs.CountAsync()).Should().Be(80);
    }

    [PostgresFact]
    public async Task ExecuteAccountChanges_WithTheRealExecutor_PreviewsTheSetAndEachMemberOnce()
    {
        var counter = new CountingDbCommandInterceptor();
        var previews = new List<string>();
        await using var app = await StartAsync(counter, previews);
        var approval = await ApproveTwoDeletesAndFourRenamesAsync(app);
        await using var scope = app.CreateScope();
        var controller = ActivatorUtilities.CreateInstance<AiController>(scope.ServiceProvider);
        controller.ControllerContext = SignedIn(approval.UserId);
        counter.Reset();
        previews.Clear();

        var result = await controller.ExecutePendingOperation(approval.PendingOperationId, new(approval.Token), default);

        var response = result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<AgentExecuteOperationResponse>().Subject;
        response.Operation.Status.Should().Be(AgentOperationStatus.Succeeded, response.Operation.PolicyReason);
        previews.Should().Equal([AccountChangeSet.OperationName, "bulk_delete_habits", "bulk_update_habits"],
            "the route checks the set once and the transaction checks each member once");
        counter.CommandCount.Should().BeLessThanOrEqualTo(CommandCeiling);
    }

    [PostgresFact]
    public async Task Executor_RefusesAChangeSetWhoseHabitChangedAfterTheApproval()
    {
        await using var app = await StartAsync(new CountingDbCommandInterceptor(), []);
        var approval = await ApproveTwoDeletesAndFourRenamesAsync(app);
        await app.ExecuteSqlAsync($"UPDATE \"Habits\" SET \"Title\" = 'Tea' WHERE \"Id\" = '{approval.HabitIds[^1]}'");
        await using var scope = app.CreateScope();
        var services = scope.ServiceProvider;
        var stored = services.GetRequiredService<IPendingAgentOperationStore>()
            .GetExecution(approval.UserId, approval.PendingOperationId)!;

        var response = await services.GetRequiredService<IAgentOperationExecutor>().ExecuteAsync(new(approval.UserId,
            stored.OperationId, stored.Arguments, stored.Surface, AgentAuthMethod.Jwt, ConfirmationToken: approval.Token)
        { RequiresConfirmedOperation = true });

        response.Operation.PolicyReason.Should().Be("stale_preview");
        var habits = await app.ReadAsync(db => db.Habits.AsNoTracking().ToListAsync());
        habits.Select(habit => habit.Title).Should().BeEquivalentTo(
            ["Water", "Water - 710ml", "Water - 710ml", "Water - 710ml", "Water - 710ml", "Water - 710ml", "Tea"]);
    }

    private static Task<PostgresOrbitApp> StartAsync(CountingDbCommandInterceptor counter, List<string> previews) =>
        PostgresOrbitApp.StartAsync(services =>
        {
            services.ConfigureDbContext<OrbitDbContext>(options => options.AddInterceptors(counter));
            services.Replace(ServiceDescriptor.Scoped<IPendingOperationChangePreviewer>(provider => new PreviewRecorder(
                ActivatorUtilities.CreateInstance<PendingOperationChangePreviewer>(provider), previews)));
        });

    private static async Task<ApprovedSet> ApproveTwoDeletesAndFourRenamesAsync(PostgresOrbitApp app)
    {
        await using var scope = app.CreateScope();
        return await ApproveTwoDeletesAndFourRenamesAsync(scope.ServiceProvider, null);
    }

    private static async Task<ApprovedSet> ApproveTwoDeletesAndFourRenamesAsync(IServiceProvider services,
        AgentClientContext? clientContext)
    {
        var user = User.Create("Eval", "eval@example.com").Value;
        user.StartTrial(DateTime.UtcNow.AddDays(7));
        var parent = Water(user.Id, "Water", null);
        var children = Enumerable.Range(0, 6).Select(_ => Water(user.Id, "Water - 710ml", parent.Id)).ToArray();
        var db = services.GetRequiredService<OrbitDbContext>();
        db.Users.Add(user);
        db.Habits.AddRange([parent, .. children]);
        await db.SaveChangesAsync();
        var ids = children.Select(child => child.Id).ToArray();
        var conversation = clientContext?.ConversationId is { } conversationId
            ? new PendingOperationConversation(conversationId, DateTime.UtcNow)
            : null;

        var executor = services.GetRequiredService<IAgentOperationExecutor>();
        var held = new List<PendingAgentOperation>
        {
            await HoldAsync("bulk_delete_habits", new { habit_ids = ids.Take(2) }),
            await HoldAsync("bulk_update_habits",
                new { items = ids.Skip(2).Select(id => new { habit_id = id, updates = new { title = "Water - 1.18L" } }) })
        };
        var combined = await ActivatorUtilities.CreateInstance<AccountChangeSetService>(services)
            .CombineAsync(user.Id, held, default, clientContext, conversation: conversation);
        var pendingId = combined!.PendingOperation.Id;
        var token = services.GetRequiredService<IPendingAgentOperationStore>().Confirm(user.Id, pendingId)!.ConfirmationToken;
        return new(user.Id, ids, pendingId, token);

        async Task<PendingAgentOperation> HoldAsync(string operationId, object values) =>
            (await executor.ExecuteAsync(new(user.Id, operationId, JsonSerializer.SerializeToElement(values),
                AgentExecutionSurface.Chat, AgentAuthMethod.Jwt, ClientContext: clientContext)
            { PendingOperationConversation = conversation })).PendingOperation!;
    }

    private static ServiceProvider BuildSqliteServices(SqliteOrbitDbContextFactory database, List<string> previews)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Database=unused;Username=unused",
            ["AI:ApiKey"] = "unused-test-key",
            ["AI:BaseUrl"] = "http://127.0.0.1:9/v1",
            ["Storage:S3:Bucket"] = "orbit-test",
            ["Storage:S3:Region"] = "us-east-2",
            ["Storage:S3:PublicBaseUrl"] = "https://example.test",
            ["Storage:S3:AccessKeyId"] = "test-key",
            ["Storage:S3:SecretAccessKey"] = "test-secret",
            ["Ses:AccessKeyId"] = "key",
            ["Ses:SecretAccessKey"] = "secret",
            ["Ses:Region"] = "us-east-2",
            ["Ses:FromEmail"] = "Orbit <test@example.test>",
            ["Ses:SupportEmail"] = "test@example.test",
            ["Ses:MarketingFromEmail"] = "Orbit <news@example.test>",
            ["Ses:TransactionalConfigurationSet"] = "orbit-transactional",
            ["Ses:MarketingConfigurationSet"] = "orbit-marketing",
            ["Ses:TopicArn"] = "arn:aws:sns:us-east-2:000000000000:orbit-test"
        });
        builder.AddOrbitDatabase().AddOrbitAiServices().AddOrbitInfrastructure().AddOrbitRateLimiting()
            .AddOrbitProductAnalytics();
        builder.Services.RemoveAll<DbContextOptions<OrbitDbContext>>();
        builder.Services.RemoveAll<OrbitDbContext>();
        builder.Services.AddScoped(_ => database.CreateContext());
        builder.Services.Replace(ServiceDescriptor.Singleton<IHttpContextAccessor>(
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() }));
        builder.Services.Replace(ServiceDescriptor.Singleton(Substitute.For<IAccountEventBus>()));
        builder.Services.Replace(ServiceDescriptor.Singleton<IBackgroundJobClient>(new PostgresOrbitApp.RecordingJobClient()));
        builder.Services.Replace(ServiceDescriptor.Scoped<IPendingOperationChangePreviewer>(provider => new PreviewRecorder(
            ActivatorUtilities.CreateInstance<PendingOperationChangePreviewer>(provider), previews)));
        return builder.Services.BuildServiceProvider();
    }

    private static Habit Water(Guid userId, string title, Guid? parentId) => Habit.Create(new HabitCreateParams(
        HabitSchedule.Recurring, userId, title, FrequencyUnit.Day, 1, new(2026, 12, 17), ParentHabitId: parentId)).Value;

    private static ControllerContext SignedIn(Guid userId) => new()
    {
        HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString())], "Test"))
        }
    };

    private sealed record ApprovedSet(Guid UserId, Guid[] HabitIds, Guid PendingOperationId, string Token);

    private sealed class PreviewRecorder(IPendingOperationChangePreviewer inner, List<string> previews)
        : IPendingOperationChangePreviewer
    {
        public Task<Result<PendingOperationChangePreview?>> PreviewAsync(Guid userId, string operationId, JsonElement arguments,
            CancellationToken cancellationToken = default, AgentClientContext? clientContext = null)
        {
            previews.Add(operationId);
            return inner.PreviewAsync(userId, operationId, arguments, cancellationToken, clientContext);
        }
    }
}
