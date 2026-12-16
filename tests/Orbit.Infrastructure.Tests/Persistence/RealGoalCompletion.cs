using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Orbit.Application.Gamification.Services;
using Orbit.Application.Goals.Services;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Services;

namespace Orbit.Infrastructure.Tests.Persistence;

/// <summary>Builds the real goal completion service and the real gamification service over a SQLite context. Only Infrastructure ports are substituted.</summary>
internal static class RealGoalCompletion
{
    public static IGoalCompletionService Create(OrbitDbContext dbContext, IUnitOfWork unitOfWork, IUserDateService dates) =>
        new GoalCompletionService(new GenericRepository<Goal>(dbContext), CreateGamification(dbContext, unitOfWork, dates), unitOfWork, dates);

    public static IGamificationService CreateGamification(OrbitDbContext dbContext, IUnitOfWork unitOfWork, IUserDateService dates)
    {
        var repos = new GamificationRepositories(
            new GenericRepository<User>(dbContext),
            new GenericRepository<Habit>(dbContext),
            new GenericRepository<HabitLog>(dbContext),
            new GenericRepository<Goal>(dbContext),
            new GenericRepository<UserAchievement>(dbContext),
            new GenericRepository<Notification>(dbContext),
            new GenericRepository<XpAwardLog>(dbContext),
            new FoundingAchievementReader(dbContext));
        return new GamificationService(
            repos,
            Substitute.For<Hangfire.IBackgroundJobClient>(),
            dates,
            new XpAwarder(new GenericRepository<XpAwardLog>(dbContext)),
            unitOfWork,
            Substitute.For<IFeatureFlagService>(),
            NullLogger<GamificationService>.Instance,
            new Orbit.Application.Habits.Services.HabitScheduleSnapshotStore(
                new GenericRepository<Habit>(dbContext)));
    }
}
