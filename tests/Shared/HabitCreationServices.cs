using Hangfire;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Orbit.Application.Gamification.Services;
using Orbit.Application.Goals.Services;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Services;

namespace Orbit.Tests.Shared;

/// <summary>The real goal and achievement services that a habit creation calls, over the ports of one test.</summary>
internal sealed record HabitCreationServices(IGoalCompletionService Goals, IGamificationService Gamification)
{
    internal static HabitCreationServices Over(OrbitDbContext db, IUnitOfWork unitOfWork, IUserDateService dates) =>
        Build(new(new GenericRepository<User>(db), new GenericRepository<Habit>(db), new GenericRepository<HabitLog>(db),
            new GenericRepository<Goal>(db), new GenericRepository<UserAchievement>(db), new GenericRepository<Notification>(db),
            new GenericRepository<XpAwardLog>(db), new FoundingAchievementReader(db)), unitOfWork, dates);

    /// <summary>Over empty ports: the user repository finds nobody, so no achievement is granted.</summary>
    internal static HabitCreationServices OverEmptyPorts(
        IUnitOfWork unitOfWork, IUserDateService dates, IGenericRepository<Goal>? goals = null) =>
        Build(new(Substitute.For<IGenericRepository<User>>(), Substitute.For<IGenericRepository<Habit>>(),
            Substitute.For<IGenericRepository<HabitLog>>(), goals ?? Substitute.For<IGenericRepository<Goal>>(),
            Substitute.For<IGenericRepository<UserAchievement>>(), Substitute.For<IGenericRepository<Notification>>(),
            Substitute.For<IGenericRepository<XpAwardLog>>(), Substitute.For<IFoundingAchievementReader>()), unitOfWork, dates);

    private static HabitCreationServices Build(GamificationRepositories repos, IUnitOfWork unitOfWork, IUserDateService dates)
    {
        var flags = Substitute.For<IFeatureFlagService>();
        flags.GetEnabledKeysForUserAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(new List<string>());
        var gamification = new GamificationService(repos, Substitute.For<IBackgroundJobClient>(), dates,
            new XpAwarder(repos.XpAwardLogRepository), unitOfWork, flags, NullLogger<GamificationService>.Instance,
            new HabitScheduleSnapshotStore(repos.HabitRepository));
        return new(new GoalCompletionService(repos.GoalRepository, gamification, unitOfWork, dates), gamification);
    }
}
