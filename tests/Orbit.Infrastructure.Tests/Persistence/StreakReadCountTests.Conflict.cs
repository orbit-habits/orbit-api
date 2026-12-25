using FluentAssertions;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Orbit.Application.Habits.Commands;
using Orbit.Application.Referrals.Commands;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Tests.Controllers;

namespace Orbit.Infrastructure.Tests.Persistence;

public partial class StreakReadCountTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Log_AccountSavedAtTheSameMoment_KeepsTheNewStreak(bool conflict)
    {
        var counter = new CountingDbCommandInterceptor();
        var race = new XpSaveConflict();
        using var factory = new SqliteOrbitDbContextFactory(counter, race);
        var db = factory.Context;
        var user = SeedUser(db);
        var habit = SeedHabit(user, "Good", false);
        var second = SeedHabit(user, "Second", false);
        for (var day = 1; day <= 5; day++)
            habit.Log(Today.AddDays(-day), advanceDueDate: false).IsSuccess.Should().BeTrue();
        user.SetStreakState(5, 5, Today.AddDays(-1));
        db.Habits.AddRange(habit, second);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        race.IsArmed = conflict;
        counter.Reset();
        var result = await TapDoneAsync(db, user, habit.Id);
        var firstTapUserWrites = UserWrites(counter);
        var stored = await db.Users.AsNoTracking().SingleAsync();
        counter.Reset();
        await TapDoneAsync(db, user, second.Id);
        var secondTapUserWrites = UserWrites(counter);

        race.WasHit.Should().Be(conflict);
        result.CurrentStreak.Should().Be(6);
        stored.CurrentStreak.Should().Be(6);
        stored.LastActiveDate.Should().Be(Today);
        stored.TotalXp.Should().BePositive();
        if (!conflict)
            (firstTapUserWrites, secondTapUserWrites).Should().Be((3, 1), "only the first tap of a day has a new streak to save");
    }

    [Fact]
    public async Task Log_AccountSavedByOthersAtEachTryOfTheStreak_AnswersTheTapAndTheNextTapSavesTheStreak()
    {
        var race = new StreakSaveConflict();
        using var factory = new SqliteOrbitDbContextFactory(race);
        var db = factory.Context;
        var user = SeedUser(db);
        var habit = SeedHabit(user, "Good", false);
        var second = SeedHabit(user, "Second", false);
        for (var day = 1; day <= 5; day++)
            habit.Log(Today.AddDays(-day), advanceDueDate: false).IsSuccess.Should().BeTrue();
        user.SetStreakState(5, 5, Today.AddDays(-1));
        db.Habits.AddRange(habit, second);
        await db.SaveChangesAsync();

        race.IsArmed = true;
        var result = await TapDoneAsync(db, user, habit.Id);
        race.IsArmed = false;
        var afterFirstTap = await db.Users.AsNoTracking().SingleAsync();
        await TapDoneAsync(db, user, second.Id);

        race.Hits.Should().Be(3);
        result.CurrentStreak.Should().Be(6);
        (await db.HabitLogs.CountAsync(log => log.HabitId == habit.Id && log.Date == Today)).Should().Be(1);
        afterFirstTap.TotalXp.Should().BePositive("the later steps of the tap still run");
        (await db.Users.AsNoTracking().SingleAsync()).CurrentStreak.Should().Be(6);
    }

    private static async Task<LogHabitResponse> TapDoneAsync(OrbitDbContext db, User user, Guid habitId)
    {
        db.ChangeTracker.Clear();
        var habits = new GenericRepository<Habit>(db);
        var logs = new GenericRepository<HabitLog>(db);
        var notifications = new GenericRepository<Notification>(db);
        var unit = new UnitOfWork(db, new DatabaseConnectionSettings());
        var dates = Dates(user);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        await using var provider = RealMediator.Create(services => services
            .AddSingleton<IUnitOfWork>(unit)
            .AddSingleton(new ReferralRepositories(new GenericRepository<User>(db), new GenericRepository<Referral>(db), habits, logs, notifications))
            .AddSingleton(Substitute.For<IBackgroundJobClient>())
            .AddSingleton(dates)
            .AddSingleton(TimeProvider.System));
        var result = await new LogHabitCommandHandler(
            new LogHabitRepositories(habits, logs, new GenericRepository<User>(db), new GenericRepository<SentReminder>(db), notifications),
            new LogHabitServices(dates, Streak(db, dates), RealGoalCompletion.CreateGamification(db, unit, dates),
                RealGoalCompletion.Create(db, unit, dates), RealMediator.Of(provider), Substitute.For<IPayGateService>()),
            unit, cache, NullLogger<LogHabitCommandHandler>.Instance).Handle(new(user.Id, habitId), default);
        result.IsSuccess.Should().BeTrue(result.Error);
        return result.Value;
    }

    private static int UserWrites(CountingDbCommandInterceptor counter) =>
        counter.Commands.Count(command => command.Sql.Contains("UPDATE \"Users\"", StringComparison.Ordinal));

    /// <summary>Another request wins the user row at the first save that pays XP.</summary>
    private sealed class XpSaveConflict : SaveChangesInterceptor
    {
        public bool IsArmed { get; set; }
        public bool WasHit { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!IsArmed || !eventData.Context!.ChangeTracker.Entries<XpAwardLog>().Any(entry => entry.State == EntityState.Added))
                return ValueTask.FromResult(result);
            IsArmed = false;
            WasHit = true;
            throw new DbUpdateConcurrencyException("another request saved the account");
        }
    }

    /// <summary>Another request wins the user row at each save of a new streak.</summary>
    private sealed class StreakSaveConflict : SaveChangesInterceptor
    {
        public bool IsArmed { get; set; }
        public int Hits { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!IsArmed || !eventData.Context!.ChangeTracker.Entries<User>()
                    .Any(entry => entry.Property(user => user.CurrentStreak).IsModified))
                return ValueTask.FromResult(result);
            Hits++;
            throw new DbUpdateConcurrencyException("another request saved the account");
        }
    }
}
