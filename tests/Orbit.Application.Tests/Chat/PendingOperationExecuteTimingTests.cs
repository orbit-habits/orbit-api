using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Tests.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Services;

namespace Orbit.Application.Tests.Chat;

public class PendingOperationExecuteTimingTests
{
    [Theory]
    [InlineData(2999, LogLevel.Debug)]
    [InlineData(3000, LogLevel.Warning)]
    public void Timing_LogsAWarningOnlyFromThreeSeconds(int milliseconds, LogLevel expected)
    {
        var clock = new ChatTimingClock();
        var logger = new RecordingLogger();

        using (new PendingOperationExecuteTiming(logger, Guid.NewGuid(), "trace", default, clock))
            clock.Advance(milliseconds);

        logger.Entries.Should().ContainSingle().Which.Level.Should().Be(expected);
    }

    [Fact]
    public void Timing_CallerCancelsDuringApply_LogsPhasesAndCommandTotals()
    {
        var clock = new ChatTimingClock();
        var logger = new RecordingLogger();
        var interceptor = new SlowQueryCommandInterceptor(
            NullLogger<SlowQueryCommandInterceptor>.Instance, new DatabaseConnectionSettings());
        using var caller = new CancellationTokenSource();

        using (var timing = new PendingOperationExecuteTiming(logger, Guid.NewGuid(), "trace", caller.Token, clock))
        {
            timing.OperationId = AccountChangeSet.OperationName;
            interceptor.LogIfSlow(TimeSpan.FromMilliseconds(20));
            clock.Advance(100);
            timing.Enter(PendingExecutePhase.Apply);
            interceptor.LogIfSlow(TimeSpan.FromMilliseconds(900));
            clock.Advance(15_000);
            caller.Cancel();
        }

        logger.Entries.Should().ContainSingle().Which.Message.Should()
            .Contain("apply_account_changes execute took 15100ms: check 100ms, apply 15000ms, detail 0ms")
            .And.Contain("2 database commands took 920ms")
            .And.Contain("last phase Apply; caller canceled True");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplyAccountChanges_BuildsOnePreviewForEachMemberAndNoneForTheSet(bool withOffersClient)
    {
        using var db = new OrbitDbContext(new DbContextOptionsBuilder<OrbitDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var user = User.Create("Alex", "alex@example.com").Value;
        var habits = Enumerable.Range(0, 6).Select(_ => Habit.Create(new HabitCreateParams(HabitSchedule.Recurring,
            user.Id, "Water", FrequencyUnit.Day, 1, new(2026, 12, 17))).Value).ToArray();
        db.Users.Add(user);
        db.Habits.AddRange(habits);
        await db.SaveChangesAsync();
        IAiTool[] tools = [new SucceedingTool("bulk_delete_habits"), new SucceedingTool("bulk_update_habits")];
        var registry = new AiToolRegistry(tools);
        var catalog = new AgentCatalogService(tools);
        var store = new PendingAgentOperationStore(db, Options.Create(new AgentPlatformSettings()));
        var bridge = Substitute.For<IAgentStepUpAuthorizationBridge>();
        bridge.GetRequiredConfirmationAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((AgentConfirmationRequirement?)null);
        var ownership = Substitute.For<IAgentTargetOwnershipService>();
        ownership.GetDenialReasonAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<JsonElement>(), Arg.Any<CancellationToken>()).Returns((string?)null);
        var policy = new AgentPolicyEvaluator(db, catalog, store, bridge, new FeatureFlagService(db, cache, Substitute.For<IHostEnvironment>(), new ConfigurationBuilder().Build()));
        var real = new PendingOperationChangePreviewer(new GenericRepository<Habit>(db), new GenericRepository<Goal>(db),
            new GenericRepository<Tag>(db), Substitute.For<IUserDateService>(), registry);
        var built = new List<string>();
        var previewer = new PreviewRecorder(real, built);
        var unit = new UnitOfWork(db, new DatabaseConnectionSettings());
        var executor = new AgentOperationExecutor(catalog, policy, Substitute.For<IAgentAuditService>(), ownership, bridge,
            registry, previewer, store, unit, NullLogger<AgentOperationExecutor>.Instance);
        var clientContext = withOffersClient
            ? new AgentClientContext("web", "en", ConversationId: Guid.NewGuid(), SupportsParts: true,
                SupportsPendingOperationChanges: true, SupportsProactiveOffers: true)
            : null;
        var held = new List<PendingAgentOperation>
        {
            await HoldAsync("bulk_delete_habits", new { habit_ids = habits.Take(2).Select(habit => habit.Id) }),
            await HoldAsync("bulk_update_habits",
                new { items = habits.Skip(2).Select(habit => new { habit_id = habit.Id, updates = new { title = "Water - 1.18L" } }) })
        };
        var pendingId = (await new AccountChangeSetService(store, real, catalog, registry)
            .CombineAsync(user.Id, held, default, clientContext))!.PendingOperation.Id;
        var token = store.Confirm(user.Id, pendingId)!.ConfirmationToken;
        var approved = store.GetExecution(user.Id, pendingId)!;
        built.Clear();

        var response = await executor.ExecuteAsync(new(user.Id, approved.OperationId, approved.Arguments, approved.Surface,
            AgentAuthMethod.Jwt, ConfirmationToken: token, ClientContext: clientContext)
        { RequiresConfirmedOperation = true });

        response.Operation.Status.Should().Be(AgentOperationStatus.Succeeded, response.Operation.PolicyReason);
        built.Should().Equal("bulk_delete_habits", "bulk_update_habits");

        async Task<PendingAgentOperation> HoldAsync(string operationId, object values) =>
            (await executor.ExecuteAsync(new(user.Id, operationId, JsonSerializer.SerializeToElement(values),
                AgentExecutionSurface.Chat, AgentAuthMethod.Jwt, ClientContext: clientContext))).PendingOperation!;
    }

    private sealed class PreviewRecorder(IPendingOperationChangePreviewer inner, List<string> built)
        : IPendingOperationChangePreviewer
    {
        public Task<Result<PendingOperationChangePreview?>> PreviewAsync(Guid userId, string operationId, JsonElement arguments,
            CancellationToken cancellationToken = default, AgentClientContext? clientContext = null)
        {
            built.Add(operationId);
            return inner.PreviewAsync(userId, operationId, arguments, cancellationToken, clientContext);
        }
    }

    private sealed class SucceedingTool(string name) : IAiTool, ITransactionalAiTool
    {
        public string Name => name;
        public string Description => name;
        public object GetParameterSchema() => new
        {
            type = "object",
            properties = new
            {
                updates = new
                {
                    type = "object",
                    properties = new { title = new { type = "string" }, description = new { type = "string" } }
                },
                items = new
                {
                    type = "array",
                    items = new
                    {
                        type = "object",
                        properties = new
                        {
                            habit_id = new { type = "string" },
                            updates = new { type = "object", properties = new { title = new { type = "string" } } }
                        }
                    }
                }
            }
        };
        public Task<ToolResult> ExecuteAsync(JsonElement args, Guid userId, CancellationToken ct) =>
            Task.FromResult(new ToolResult(true));
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception)));
    }
}
