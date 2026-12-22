using System.Text.Json;
using FluentAssertions;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Application.Gamification.Services;
using Orbit.Application.Goals.Services;
using Orbit.Application.Habits.Commands;
using Orbit.Application.Referrals.Commands;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Tests.Persistence;

namespace Orbit.Infrastructure.Tests.Services;

public class BulkLogReferralCompletionTests
{
    [Fact]
    public async Task BulkLogHabitsCommand_OnThirdQualifyingDay_CompletesPendingReferral()
    {
        using var database = new SqliteOrbitDbContextFactory();
        var (referrerId, referredId, firstHabitId, secondHabitId, today) = await SeedTwoLoggedDaysAsync(database.Context);
        var jobs = CreateJobClient();
        await using var provider = CreateServices(database, today, jobs);

        await using (var scope = provider.CreateAsyncScope())
        {
            var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();
            var result = await mediator.Send(
                new BulkLogHabitsCommand(referredId, [new(firstHabitId, today), new(secondHabitId, today)]),
                CancellationToken.None);

            result.IsSuccess.Should().BeTrue();
            result.Value.Results.Should().HaveCount(2).And.OnlyContain(r => r.Status == BulkItemStatus.Success);
        }

        await AssertReferralRewardedAsync(database, referrerId, referredId, jobs);
    }

    [Fact]
    public async Task BulkLogHabitsTool_OnThirdQualifyingDay_CompletesPendingReferral()
    {
        using var database = new SqliteOrbitDbContextFactory();
        var (referrerId, referredId, firstHabitId, secondHabitId, today) = await SeedTwoLoggedDaysAsync(database.Context);
        var jobs = CreateJobClient();
        await using var provider = CreateServices(database, today, jobs);

        await using (var scope = provider.CreateAsyncScope())
        {
            var tool = scope.ServiceProvider.GetRequiredService<BulkLogHabitsTool>();
            using var args = JsonDocument.Parse($$"""{"habit_ids":["{{firstHabitId}}","{{secondHabitId}}"]}""");
            var result = await tool.ExecuteAsync(args.RootElement, referredId, CancellationToken.None);

            result.Success.Should().BeTrue();
        }

        await AssertReferralRewardedAsync(database, referrerId, referredId, jobs);
    }

    [Fact]
    public async Task BulkLogHabitsCommand_WhenReferralRewardQueueFails_StillPersistsLoggedHabits()
    {
        using var database = new SqliteOrbitDbContextFactory();
        var (_, referredId, firstHabitId, secondHabitId, today) = await SeedTwoLoggedDaysAsync(database.Context);
        var jobs = Substitute.For<IBackgroundJobClient>();
        jobs.Create(Arg.Any<Job>(), Arg.Any<IState>())
            .Returns(_ => throw new InvalidOperationException("queue unavailable"));
        await using var provider = CreateServices(database, today, jobs);

        await using (var scope = provider.CreateAsyncScope())
        {
            var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();
            var result = await mediator.Send(
                new BulkLogHabitsCommand(referredId, [new(firstHabitId, today), new(secondHabitId, today)]),
                CancellationToken.None);

            result.IsSuccess.Should().BeTrue();
            result.Value.Results.Should().HaveCount(2).And.OnlyContain(r => r.Status == BulkItemStatus.Success);
        }

        await using var verification = database.CreateContext();
        (await verification.HabitLogs.CountAsync(l => l.Date == today)).Should().Be(2);
        (await verification.Referrals.AsNoTracking().SingleAsync()).Status.Should().Be(ReferralStatus.Pending);
        jobs.Received(1).Create(Arg.Any<Job>(), Arg.Any<IState>());
    }

    private static async Task<(Guid ReferrerId, Guid ReferredId, Guid FirstHabitId, Guid SecondHabitId, DateOnly Today)> SeedTwoLoggedDaysAsync(
        OrbitDbContext db)
    {
        var nowAtUtc = DateTime.UtcNow;
        var today = DateOnly.FromDateTime(nowAtUtc);
        var referrer = User.Create("Referrer", "referrer@example.com").Value;
        var referred = User.Create("Referred", "referred@example.com").Value;
        referred.SetReferredBy(referrer.Id);
        var referral = Referral.Create(referrer.Id, referred.Id);
        typeof(User).GetProperty("CreatedAtUtc")!.SetValue(referred, nowAtUtc.AddDays(-3));
        typeof(Referral).GetProperty("CreatedAtUtc")!.SetValue(referral, nowAtUtc.AddDays(-3));

        var firstHabit = Habit.Create(new HabitCreateParams(
            HabitSchedule.Recurring, referred.Id, "Drink water", FrequencyUnit.Day, 1, DueDate: today.AddDays(-2))).Value;
        var secondHabit = Habit.Create(new HabitCreateParams(
            HabitSchedule.Recurring, referred.Id, "Read", FrequencyUnit.Day, 1, DueDate: today.AddDays(-2))).Value;

        db.AddRange(referrer, referred, referral, firstHabit, secondHabit);
        db.HabitLogs.Add(HabitLog.FromScheduleRead(Guid.NewGuid(), firstHabit.Id, today.AddDays(-2), 1, 0, nowAtUtc.AddDays(-2)));
        db.HabitLogs.Add(HabitLog.FromScheduleRead(Guid.NewGuid(), firstHabit.Id, today.AddDays(-1), 1, 0, nowAtUtc.AddDays(-1)));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        return (referrer.Id, referred.Id, firstHabit.Id, secondHabit.Id, today);
    }

    private static IBackgroundJobClient CreateJobClient()
    {
        var jobs = Substitute.For<IBackgroundJobClient>();
        jobs.Create(Arg.Any<Job>(), Arg.Any<IState>()).Returns("queued");
        return jobs;
    }

    private static ServiceProvider CreateServices(
        SqliteOrbitDbContextFactory database,
        DateOnly today,
        IBackgroundJobClient jobs)
    {
        var dates = Substitute.For<IUserDateService>();
        dates.GetUserTimeZoneAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(TimeZoneInfo.Utc);
        dates.GetUserTodayAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(today);
        dates.GetUserWeekStartDayAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(1);

        var services = new ServiceCollection()
            .AddLogging()
            .AddMemoryCache();
        services.AddScoped(_ => database.CreateContext());
        services.AddScoped(typeof(IGenericRepository<>), typeof(GenericRepository<>));
        services.AddSingleton(new DatabaseConnectionSettings());
        services.AddScoped<IUnitOfWork, UnitOfWork>();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(dates);
        services.AddSingleton(Substitute.For<IUserStreakService>());
        services.AddSingleton(Substitute.For<IGamificationService>());
        services.AddSingleton(Substitute.For<IGoalCompletionService>());
        services.AddSingleton(jobs);
        services.AddScoped<BulkLogServices>();
        services.AddScoped<ReferralRepositories>();
        services.AddScoped(_ => Substitute.For<IIdempotencyContext>());
        services.AddScoped<IIdempotencyStore, IdempotencyStore>();
        services.AddScoped<BulkHabitReplayPlanner>();
        services.AddScoped<BulkLogHabitsTool>();
        services.AddMediatR(configuration =>
            configuration.RegisterServicesFromAssemblyContaining<BulkLogHabitsCommand>());
        return services.BuildServiceProvider();
    }

    private static async Task AssertReferralRewardedAsync(
        SqliteOrbitDbContextFactory database,
        Guid referrerId,
        Guid referredId,
        IBackgroundJobClient jobs)
    {
        await using var verification = database.CreateContext();
        var referral = await verification.Referrals.AsNoTracking().SingleAsync();
        referral.Status.Should().Be(ReferralStatus.Rewarded);
        referral.RewardGrantedAtUtc.Should().NotBeNull();

        var referrer = await verification.Users.AsNoTracking().SingleAsync(u => u.Id == referrerId);
        var referred = await verification.Users.AsNoTracking().SingleAsync(u => u.Id == referredId);
        referrer.BonusProExpiresAtUtc.Should().NotBeNull();
        referred.BonusProExpiresAtUtc.Should().NotBeNull();
        jobs.Received(2).Create(Arg.Any<Job>(), Arg.Any<IState>());
    }
}
