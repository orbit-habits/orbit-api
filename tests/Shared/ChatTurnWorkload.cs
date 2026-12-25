using System.Text.Json;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Loop;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Services;
using Xunit.Abstractions;
using Orbit.Infrastructure.Tests.Persistence;

namespace Orbit.Tests.Shared;

internal sealed class ChatTurnWorkload(ITestOutputHelper output, IEncryptionService? encryption = null)
{
    private readonly CountingDbCommandInterceptor _counter = new();
    private readonly HabitMaterializations _entities = new();
    private readonly IEncryptionService _encryption = encryption ?? new EncryptionService(Options.Create(new EncryptionSettings
    {
        Key = Convert.ToBase64String(new byte[32])
    }), NullLogger<EncryptionService>.Instance);

    internal async Task RunAsync(int habitCount)
    {
        var counter = _counter;
        var entities = _entities;
        var encryption = _encryption;
        using var factory = new SqliteOrbitDbContextFactory(encryption, counter, entities);
        var db = factory.Context;
        var today = new DateOnly(2026, 4, 3);
        var user = User.Create("Workload user", "context@example.test").Value;
        var tag = Tag.Create(user.Id, "Health", "#123456").Value;
        var habits = Enumerable.Range(0, habitCount).Select(i => Habit.Create(new HabitCreateParams(
            HabitSchedule.Recurring, user.Id, $"Private habit {i}", FrequencyUnit.Day, 1,
            DueDate: today.AddDays(-49), Description: new string('x', 2000), Position: i)).Value).ToArray();
        foreach (var habit in habits)
        {
            habit.AddTag(tag);
            for (var day = 0; day < 50; day++)
                habit.Log(today.AddDays(-day), advanceDueDate: false);
        }
        db.Users.Add(user);
        db.Habits.AddRange(habits);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var dates = Substitute.For<IUserDateService>();
        dates.GetUserTodayAsync(user.Id, Arg.Any<CancellationToken>()).Returns(today);
        dates.GetUserWeekStartDayAsync(user.Id, Arg.Any<CancellationToken>()).Returns(1);
        dates.GetUserTimeZoneAsync(user.Id, Arg.Any<CancellationToken>())
            .Returns(TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo"));
        var users = new GenericRepository<User>(db);
        var repository = new GenericRepository<Habit>(db);
        var tool = new GetHistoryTool(repository, users, dates);
        var catalog = new AgentCatalogService([tool]);
        var policy = Substitute.For<IAgentPolicyEvaluator>();
        policy.EvaluateAsync(Arg.Any<AgentPolicyEvaluationContext>()).Returns(call =>
            new AgentPolicyDecision(AgentPolicyDecisionStatus.Allowed,
                catalog.GetCapability(call.Arg<AgentPolicyEvaluationContext>().CapabilityId)!));
        var ownership = Substitute.For<IAgentTargetOwnershipService>();
        ownership.GetDenialReasonAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<JsonElement>(), Arg.Any<CancellationToken>())
            .Returns((string?)null);
        var bridge = Substitute.For<IAgentStepUpAuthorizationBridge>();
        bridge.GetRequiredConfirmationAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((AgentConfirmationRequirement?)null);
        var executor = new AgentOperationExecutor(catalog, policy, Substitute.For<IAgentAuditService>(),
            ownership, bridge,
            new AiToolRegistry([tool]), Substitute.For<IPendingOperationChangePreviewer>(),
            Substitute.For<IPendingAgentOperationStore>(), Substitute.For<IUnitOfWork>(),
            NullLogger<AgentOperationExecutor>.Instance);
        var flags = Substitute.For<IFeatureFlagService>();
        flags.GetEnabledKeysForUserAsync(user.Id, Arg.Any<CancellationToken>())
            .Returns(new[] { FeatureFlagKeys.AiEvalTrace });
        var quota = Substitute.For<IPayGateService>();
        quota.TryConsumeAiMessage(user.Id, Arg.Any<IUnitOfWork>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success());
        var work = Substitute.For<IUnitOfWork>();
        work.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task>>()(call.Arg<CancellationToken>()));
        var intent = Substitute.For<IAiIntentService>();
        CapturedDbCommand[] contextCommands = [];
        var contextHabits = 0;
        intent.SendWithToolsAsync(Arg.Any<AiToolRequest>(), Arg.Any<Func<AiStreamEvent, Task>?>(),
            Arg.Any<CancellationToken>()).Returns(call =>
        {
            contextCommands = counter.Commands.ToArray();
            contextHabits = entities.Habits;
            call.Arg<AiToolRequest>().AccountContext.Should().Contain("Private habit 0").And.Contain("Health");
            return Result.Success(new AiResponse
            {
                ToolCalls = [new(tool.Name, "history", JsonSerializer.SerializeToElement(new
                {
                    from = today.AddDays(-29).ToString("yyyy-MM-dd"),
                    to = today.ToString("yyyy-MM-dd"),
                    group_by = new[] { "habit" }
                }))],
                ConversationContext = new AiConversationContext()
            });
        });
        var history = "";
        intent.ContinueAsync(Arg.Any<AiConversationContext>(), Arg.Any<IReadOnlyList<AiToolOutput>>(),
            Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>()).Returns(call =>
            {
                history = call.Arg<IReadOnlyList<AiToolOutput>>().Single().Text;
                return Result.Success(new AiResponse { TextMessage = "Here is your ranking." });
            });
        using var services = new ServiceCollection().AddLogging().AddMediatR(options => options.RegisterServicesFromAssembly(typeof(GetHistoryTool).Assembly))
            .AddSingleton<IAgentOperationExecutor>(executor)
            .AddSingleton(Substitute.For<IPendingClarificationStore>()).BuildServiceProvider();
        var handler = new ProcessUserChatCommandHandler(
            new(repository, new GenericRepository<Goal>(db), users, new GenericRepository<Tag>(db), flags),
            new(intent, new AiToolRegistry([tool]), catalog),
            new(dates, Substitute.For<IUserStreakService>(), quota, work, services.GetRequiredService<IServiceScopeFactory>(),
                executor,
                Substitute.For<IGamificationService>(), services.GetRequiredService<IMediator>(), Substitute.For<IProductAnalytics>(),
                new HabitScheduleLogReader(db), Substitute.For<IIssuedAiBlockStore>(),
                Substitute.For<IPendingAgentOperationStore>()),
            NullLogger<ProcessUserChatCommandHandler>.Instance,
            Orbit.Infrastructure.Tests.ModerationTestDouble.Clean());
        counter.Reset();
        entities.Habits = 0;

        var result = await handler.Handle(new(user.Id,
            "Rank my habits by how many times I completed them in the last 30 days",
            EvalTraceRequested: true), default);

        result.IsSuccess.Should().BeTrue();
        var timing = result.Value.EvalTrace!.Timing!;
        output.WriteLine($"habits={habitCount}; logs={habitCount * 50}; "
            + $"context_load_ms={timing.Phases.Where(p => p.Name == "context_load").Sum(p => p.Milliseconds):F2}; "
            + $"history_tool_ms={timing.Phases.Where(p => p.Name == "tool_call").Sum(p => p.Milliseconds):F2}; "
            + $"context_habit_entities={contextHabits}; context_rows={contextCommands.Sum(c => c.Rows)}");
        history.Should().Contain($"\"total\":\"{habitCount * 30}\"");
        contextHabits.Should().Be(habitCount, "the turn reads each habit of the account once");
        contextCommands.Length.Should().BeLessThanOrEqualTo(10, "the number of queries must not grow with the account");
        contextCommands.Sum(c => c.Rows).Should().BeLessThan(habitCount * 50, "the records before the period of the account text stay in the database");
        db.ChangeTracker.HasChanges().Should().BeFalse();
    }

    private sealed class HabitMaterializations : IMaterializationInterceptor
    {
        internal int Habits { get; set; }
        public object InitializedInstance(MaterializationInterceptionData data, object entity)
        {
            if (entity is Habit) Habits++;
            return entity;
        }
    }
}
