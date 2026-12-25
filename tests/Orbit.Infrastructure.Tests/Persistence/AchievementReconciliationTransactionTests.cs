using System.Data.Common;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using Orbit.Application.Gamification;
using Orbit.Application.Gamification.Queries;
using Orbit.Application.Gamification.Services;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Tests.Persistence;

/// <summary>
/// A read of the achievements takes the account lock and a transaction only when there is something to grant.
/// Two reads at the same moment still grant one time.
/// </summary>
public class AchievementReconciliationTransactionTests
{
    private static readonly DateOnly Today = new(2026, 7, 17);
    private static readonly string[] Founding =
    [
        AchievementDefinitions.Liftoff, AchievementDefinitions.FirstOrbit, AchievementDefinitions.MissionControl,
        AchievementDefinitions.GoalCrusher, AchievementDefinitions.OnboardingComplete
    ];

    private readonly CountingDbCommandInterceptor _counter = new();
    private readonly TransactionProbe _transactions = new();
    private readonly IUserDateService _dates = Substitute.For<IUserDateService>();

    [Fact]
    public async Task ProfileRead_NothingToGrant_OpensNoTransactionAndReadsTheGoalsOneTime()
    {
        using var factory = new SqliteOrbitDbContextFactory(_counter, _transactions);
        var db = factory.Context;
        var user = await SeedUserAsync(db, true, AchievementDefinitions.Liftoff, AchievementDefinitions.FirstOrbit);
        var habit = NewHabit(user.Id, Today.AddDays(-3), isBadHabit: false);
        habit.Log(Today, advanceDueDate: false).IsSuccess.Should().BeTrue();
        db.Habits.Add(habit);
        await db.SaveChangesAsync();
        StartMeasure(db);

        var profile = await ProfileHandler(db).Handle(new GetGamificationProfileQuery(user.Id), CancellationToken.None);

        profile.IsSuccess.Should().BeTrue(profile.Error);
        profile.Value.AchievementsEarned.Should().Be(2);
        _transactions.Started.Should().Be(0);
        _counter.WriteCommandCount.Should().Be(0);
        _counter.Commands.Count(command => command.Sql.Contains("FROM \"Users\"", StringComparison.Ordinal)).Should().Be(2);
        _counter.CommandCount.Should().Be(10);
    }

    [Fact]
    public async Task FoundingReconciliation_EveryAwardHeld_NeedsOneCommand()
    {
        using var factory = new SqliteOrbitDbContextFactory(_counter, _transactions);
        var db = factory.Context;
        var user = await SeedUserAsync(db, true, [.. Founding, AchievementDefinitions.BadHabitBreaker]);
        StartMeasure(db);

        var granted = await Gamification(db).ReconcileFoundingAchievementsAsync(user.Id);

        granted.Should().BeEmpty();
        _transactions.Started.Should().Be(0);
        _counter.CommandCount.Should().Be(1);
    }

    [Theory]
    [InlineData(true, 29, 0)]
    [InlineData(false, 30, 0)]
    [InlineData(true, 30, 1)]
    public async Task CleanDayReconciliation_OpensATransactionOnlyForAGrant(bool isPro, int cleanDays, int expected)
    {
        using var factory = new SqliteOrbitDbContextFactory(_counter, _transactions);
        var db = factory.Context;
        var user = await SeedUserAsync(db, isPro);
        db.Habits.Add(NewHabit(user.Id, Today.AddDays(-cleanDays), isBadHabit: true));
        await db.SaveChangesAsync();
        StartMeasure(db);

        var granted = await Gamification(db).ReconcileCleanDayAchievementAsync(user.Id);

        granted.Should().HaveCount(expected);
        _transactions.Started.Should().Be(expected);
        (await db.UserAchievements.CountAsync()).Should().Be(expected);
    }

    [Fact]
    public async Task AchievementProgress_CountsLiveGoalsOfTheUserInOneRead()
    {
        using var factory = new SqliteOrbitDbContextFactory(_counter);
        var db = factory.Context;
        var user = await SeedUserAsync(db, isPro: true);
        var other = User.Create("Other", "other-goals@example.test").Value;
        var completed = Goal.Create(user.Id, "Completed", 1, "times").Value;
        completed.MarkCompleted();
        var deleted = Goal.Create(user.Id, "Deleted", 1, "times").Value;
        deleted.MarkCompleted();
        deleted.SoftDelete();
        db.Users.Add(other);
        db.Goals.AddRange(completed, deleted, Goal.Create(user.Id, "Active", 1, "times").Value,
            Goal.Create(other.Id, "Of another account", 1, "times").Value);
        await db.SaveChangesAsync();
        StartMeasure(db);

        var metrics = await Progress(db).LoadAsync(user, new HashSet<string>(), CancellationToken.None);
        var goalCommands = _counter.Commands.Count(command => command.Sql.Contains("FROM \"Goals\"", StringComparison.Ordinal));
        db.Goals.RemoveRange(await db.Goals.IgnoreQueryFilters().ToListAsync());
        await db.SaveChangesAsync();
        var withoutGoals = await Progress(db).LoadAsync(user, new HashSet<string>(), CancellationToken.None);

        (metrics.GoalsCreated, metrics.GoalsCompleted).Should().Be((2, 1));
        goalCommands.Should().Be(1);
        (withoutGoals.GoalsCreated, withoutGoals.GoalsCompleted).Should().Be((0, 0));
    }

    [PostgresFact]
    public Task FoundingReconciliation_TwoRequestsPastTheCheckAtTheSameMoment_GrantOneTime() =>
        GrantAtTheSameMomentAsync(isBadHabit: false, AchievementDefinitions.FirstOrbit, xp: 25,
            (service, userId) => service.ReconcileFoundingAchievementsAsync(userId));

    [PostgresFact]
    public Task CleanDayReconciliation_TwoRequestsPastTheCheckAtTheSameMoment_GrantOneTime() =>
        GrantAtTheSameMomentAsync(isBadHabit: true, AchievementDefinitions.BadHabitBreaker, xp: 150,
            (service, userId) => service.ReconcileCleanDayAchievementAsync(userId));

    private Task GrantAtTheSameMomentAsync(bool isBadHabit, string achievementId, int xp,
        Func<IGamificationService, Guid, Task<IReadOnlyList<string>>> reconcile) =>
        PostgresTestDatabase.WithDatabase(async db =>
        {
            var user = await SeedUserAsync(db, isPro: true);
            db.Habits.Add(NewHabit(user.Id, Today.AddDays(-40), isBadHabit));
            await db.SaveChangesAsync();
            var bothAtTheLock = new LockMeetingPoint();
            await using var first = PostgresContext(db, bothAtTheLock);
            await using var second = PostgresContext(db, bothAtTheLock);

            var grants = await Task.WhenAll(
                reconcile(Gamification(first), user.Id),
                reconcile(Gamification(second), user.Id));

            bothAtTheLock.Arrivals.Should().Be(2);
            grants.SelectMany(granted => granted).Should().Equal(achievementId);
            (await db.UserAchievements.AsNoTracking().Select(row => row.AchievementId).ToListAsync())
                .Should().Equal(achievementId);
            (await db.Users.AsNoTracking().Where(row => row.Id == user.Id).Select(row => row.TotalXp).SingleAsync())
                .Should().Be(xp);
        });

    private static OrbitDbContext PostgresContext(OrbitDbContext db, IInterceptor interceptor) =>
        new(new DbContextOptionsBuilder<OrbitDbContext>()
            .UseNpgsql(db.Database.GetConnectionString(),
                postgres => postgres.EnableRetryOnFailure(3, TimeSpan.FromSeconds(5), null))
            .AddInterceptors(interceptor).Options);

    private async Task<User> SeedUserAsync(OrbitDbContext db, bool isPro, params string[] earned)
    {
        var user = User.Create("Awards", "awards@example.test").Value;
        if (isPro) user.SetStripeSubscription("sub", DateTime.UtcNow.AddYears(1));
        else user.StartTrial(DateTime.UtcNow.AddDays(-1));
        _dates.GetUserTodayAsync(user.Id, Arg.Any<CancellationToken>()).Returns(Today);
        db.Users.Add(user);
        db.UserAchievements.AddRange(earned.Select(id => UserAchievement.Create(user.Id, id)));
        await db.SaveChangesAsync();
        return user;
    }

    private static Habit NewHabit(Guid userId, DateOnly start, bool isBadHabit) =>
        Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, userId, "Habit", FrequencyUnit.Day, 1,
            start, IsBadHabit: isBadHabit)).Value;

    private void StartMeasure(OrbitDbContext db)
    {
        db.ChangeTracker.Clear();
        _counter.Reset();
        _transactions.Started = 0;
    }

    private IGamificationService Gamification(OrbitDbContext db) =>
        RealGoalCompletion.CreateGamification(db, new UnitOfWork(db, new DatabaseConnectionSettings()), _dates);

    private AchievementProgressService Progress(OrbitDbContext db) => new(
        new GenericRepository<Habit>(db), new GenericRepository<HabitLog>(db), new GenericRepository<Goal>(db), _dates);

    private GetGamificationProfileQueryHandler ProfileHandler(OrbitDbContext db) => new(
        new GenericRepository<User>(db), new GenericRepository<UserAchievement>(db),
        Substitute.For<IFeatureFlagService>(), Progress(db), Gamification(db));

    private sealed class TransactionProbe : DbTransactionInterceptor
    {
        public int Started { get; set; }

        public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection,
            TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            Started++;
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>Holds the first request at the account lock until the second request is there too.</summary>
    private sealed class LockMeetingPoint : DbCommandInterceptor
    {
        private readonly TaskCompletionSource _both = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrivals;

        public int Arrivals => Volatile.Read(ref _arrivals);

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("pg_advisory_xact_lock", StringComparison.Ordinal))
            {
                if (Interlocked.Increment(ref _arrivals) == 2) _both.TrySetResult();
                await _both.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
            }
            return result;
        }
    }
}
