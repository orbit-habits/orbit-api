using FluentAssertions;
using Hangfire;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Orbit.Application.Gamification.Queries;
using Orbit.Application.Goals.Services;
using Orbit.Application.Habits.Commands;
using Orbit.Application.Habits.Services;
using Orbit.Application.Referrals.Commands;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Services;
using Orbit.Infrastructure.Tests.Controllers;

namespace Orbit.Infrastructure.Tests.Persistence;

/// <summary>The completion dates of the streak are the largest read of an account, so one request reads them one time.</summary>
public partial class StreakReadCountTests
{
    private static readonly DateOnly Today = new(2026, 4, 3);

    [Theory]
    [InlineData("log", false, 6)]
    [InlineData("bulk", false, 6)]
    [InlineData("log", true, 5)]
    [InlineData("bulk", true, 5)]
    public async Task Log_ReadsTheCompletionDatesOnce(string operation, bool logsBadHabit, int expectedStreak)
    {
        var counter = new CountingDbCommandInterceptor();
        using var factory = new SqliteOrbitDbContextFactory(counter);
        var db = factory.Context;
        var user = SeedUser(db);
        var good = SeedHabit(user, "Good", false);
        var bad = SeedHabit(user, "Bad", true);
        for (var day = 1; day <= 5; day++)
            good.Log(Today.AddDays(-day), advanceDueDate: false).IsSuccess.Should().BeTrue();
        db.Habits.AddRange(good, bad);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var habits = new GenericRepository<Habit>(db);
        var logs = new GenericRepository<HabitLog>(db);
        var notifications = new GenericRepository<Notification>(db);
        var unit = new UnitOfWork(db, new DatabaseConnectionSettings());
        var dates = Dates(user);
        var streak = Streak(db, dates);
        var gamification = Substitute.For<IGamificationService>();
        var goals = new GoalCompletionService(new GenericRepository<Goal>(db), gamification, unit, dates);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        await using var provider = RealMediator.Create(services => services
            .AddSingleton<IUnitOfWork>(unit)
            .AddSingleton(new ReferralRepositories(new GenericRepository<User>(db), new GenericRepository<Referral>(db), habits, logs, notifications))
            .AddSingleton(Substitute.For<IBackgroundJobClient>())
            .AddSingleton(dates)
            .AddSingleton(TimeProvider.System));
        var habitId = logsBadHabit ? bad.Id : good.Id;
        counter.Reset();

        int previous, current;
        if (operation == "log")
        {
            var result = await new LogHabitCommandHandler(
                new LogHabitRepositories(habits, logs, new GenericRepository<User>(db), new GenericRepository<SentReminder>(db), notifications),
                new LogHabitServices(dates, streak, gamification, goals, RealMediator.Of(provider), Substitute.For<IPayGateService>()),
                unit, cache, NullLogger<LogHabitCommandHandler>.Instance).Handle(new(user.Id, habitId), default);
            result.IsSuccess.Should().BeTrue(result.Error);
            (previous, current) = (result.Value.PreviousStreak!.Value, result.Value.CurrentStreak);
        }
        else
        {
            var result = await new BulkLogHabitsCommandHandler(habits, logs,
                new BulkLogServices(dates, streak, gamification, notifications), goals, unit, cache,
                NullLogger<BulkLogHabitsCommandHandler>.Instance).Handle(new(user.Id, [new(habitId)]), default);
            result.IsSuccess.Should().BeTrue(result.Error);
            result.Value.Results.Should().OnlyContain(item => item.Status == BulkItemStatus.Success);
            (previous, current) = (result.Value.PreviousStreak!.Value, result.Value.CurrentStreak!.Value);
        }

        previous.Should().Be(5);
        current.Should().Be(expectedStreak);
        CompletionDateReads(counter).Should().Be(1);
        db.ChangeTracker.Clear();
        (await Streak(db, dates).CalculateAsync(user.Id))!.CurrentStreak.Should().Be(expectedStreak);
    }

    [Fact]
    public async Task StreakScreen_ReadsTheCompletionDatesOnceAndOffersTheRepair()
    {
        var counter = new CountingDbCommandInterceptor();
        using var factory = new SqliteOrbitDbContextFactory(counter);
        var db = factory.Context;
        var user = SeedUser(db);
        typeof(User).GetProperty(nameof(User.StreakFreezesAccumulated))!.SetValue(user, 2);
        var habit = SeedHabit(user, "Good", false);
        for (var day = 2; day <= 5; day++)
            habit.Log(Today.AddDays(-day), advanceDueDate: false).IsSuccess.Should().BeTrue();
        db.Habits.Add(habit);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var dates = Dates(user);
        var flags = Substitute.For<IFeatureFlagService>();
        flags.GetEnabledKeysForUserAsync(user.Id, Arg.Any<CancellationToken>()).Returns(Array.Empty<string>());
        counter.Reset();

        var result = await new GetStreakInfoQueryHandler(new GenericRepository<User>(db), new GenericRepository<StreakFreeze>(db),
            new GenericRepository<Habit>(db), dates, Streak(db, dates), flags, Substitute.For<IProductAnalytics>(),
            NullLogger<GetStreakInfoQueryHandler>.Instance).Handle(new(user.Id), default);

        result.IsSuccess.Should().BeTrue(result.Error);
        result.Value.IsRepairAvailable.Should().BeTrue();
        result.Value.RepairableGapDates.Should().Equal(Today.AddDays(-1));
        CompletionDateReads(counter).Should().Be(1);
    }

    private static int CompletionDateReads(CountingDbCommandInterceptor counter) => counter.Commands.Count(command =>
        command.Sql.StartsWith("SELECT DISTINCT", StringComparison.Ordinal)
        && command.Sql.Contains("\"HabitLogs\"", StringComparison.Ordinal));

    private static User SeedUser(OrbitDbContext db)
    {
        var user = User.Create("Streak", "streak-reads@example.test").Value;
        user.SetStripeSubscription("sub", DateTime.UtcNow.AddYears(1));
        user.SetTimeZone("UTC");
        db.Users.Add(user);
        return user;
    }

    private static Habit SeedHabit(User user, string title, bool bad) => Habit.Create(new HabitCreateParams(
        HabitSchedule.Recurring, user.Id, title, FrequencyUnit.Day, 1, Today, IsBadHabit: bad,
        CreatedAtUtc: Today.AddDays(-5).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc))).Value;

    private static IUserDateService Dates(User user)
    {
        var dates = Substitute.For<IUserDateService>();
        dates.GetUserTodayAsync(user.Id, Arg.Any<CancellationToken>()).Returns(Today);
        dates.GetUserWeekStartDayAsync(user.Id, Arg.Any<CancellationToken>()).Returns(1);
        dates.GetUserTimeZoneAsync(user.Id, Arg.Any<CancellationToken>()).Returns(TimeZoneInfo.Utc);
        return dates;
    }

    private static UserStreakService Streak(OrbitDbContext db, IUserDateService dates) => new(
        new UserStreakRepositories(new GenericRepository<User>(db), new GenericRepository<HabitLog>(db), new GenericRepository<StreakFreeze>(db)),
        dates, new HabitScheduleSnapshotStore(new GenericRepository<Habit>(db)));
}
