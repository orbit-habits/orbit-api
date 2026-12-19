using Hangfire;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Common;
using Orbit.Application.Gamification.Services;
using Orbit.Application.Goals.Services;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Services;

namespace Orbit.Infrastructure.Tests.Controllers;

internal static class ChatTurnPipeline
{
    /// <summary>
    /// Adds the real chat handler and its Application services to the real MediatR pipeline. The repositories, the
    /// unit of work and the block store use the database that the caller registers. Each other port is a substitute
    /// that a test configures through the provider.
    /// </summary>
    public static IServiceCollection AddChatTurnPipeline(this IServiceCollection services)
    {
        services.AddRealMediator();
        var config = Substitute.For<IAppConfigService>();
        config.GetAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(call => call.ArgAt<int>(1));
        var dates = Substitute.For<IUserDateService>();
        dates.GetUserTodayAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(new DateOnly(2026, 1, 1));
        return services
            .AddSingleton(config)
            .AddSingleton(dates)
            .AddSingleton(Substitute.For<IAiIntentService>())
            .AddSingleton(Substitute.For<IAgentOperationExecutor>())
            .AddSingleton(Substitute.For<IFeatureFlagService>())
            .AddSingleton(Substitute.For<IUserStreakService>())
            .AddSingleton(Substitute.For<ISystemPromptBuilder>())
            .AddSingleton(Substitute.For<IPendingClarificationStore>())
            .AddSingleton(Substitute.For<IPendingAgentOperationStore>())
            .AddSingleton(Substitute.For<IHabitScheduleLogReader>())
            .AddSingleton(Substitute.For<IFoundingAchievementReader>())
            .AddSingleton(Substitute.For<IProductAnalytics>())
            .AddSingleton(Substitute.For<IBackgroundJobClient>())
            .AddSingleton(ModerationTestDouble.Clean())
            .AddScoped<AiToolRegistry>()
            .AddScoped<IAgentCatalogService>(provider => new AgentCatalogService(provider.GetServices<IAiTool>()))
            .AddScoped(typeof(IGenericRepository<>), typeof(GenericRepository<>))
            .AddScoped<IUnitOfWork>(provider => new UnitOfWork(
                provider.GetRequiredService<OrbitDbContext>(), new DatabaseConnectionSettings()))
            .AddScoped<IIssuedAiBlockStore, IssuedAiBlockStore>()
            .AddScoped<IPayGateService, PayGateService>()
            .AddScoped<IGoalProgressReadSyncer, GoalProgressReadSyncer>()
            .AddScoped<IGamificationService, GamificationService>()
            .AddScoped<IXpAwarder, XpAwarder>()
            .AddScoped<HabitScheduleSnapshotStore>()
            .AddScoped<GamificationRepositories>()
            .AddScoped<ChatDataDependencies>()
            .AddScoped<ChatAiDependencies>()
            .AddScoped<ChatExecutionDependencies>();
    }
}
