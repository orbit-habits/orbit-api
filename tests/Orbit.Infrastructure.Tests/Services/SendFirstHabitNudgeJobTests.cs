using System.Linq.Expressions;
using System.Reflection;
using FluentAssertions;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Orbit.Application.Auth.Jobs;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Tests.Persistence;

namespace Orbit.Infrastructure.Tests.Services;

public class SendFirstHabitNudgeJobTests
{
    private const string EnglishBody = "What is one thing you want to keep up? Tell Orbit and it sets the days.";
    private const string PortugueseBody = "Que hábito você quer manter? Conte para o Orbit e ele organiza os dias.";
    private static readonly DateTimeOffset Afternoon = Utc(20, 18, 0);
    private static readonly DateTimeOffset NextMorning = Utc(21, 12, 0);

    private readonly IPushNotificationService _push = Substitute.For<IPushNotificationService>();
    private readonly IBackgroundJobClient _jobs = Substitute.For<IBackgroundJobClient>();
    private readonly IProductAnalytics _analytics = Substitute.For<IProductAnalytics>();

    [Fact]
    public void DurableJobQueue_RegistersScopedFirstHabitNudgeJob()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration["ConnectionStrings:DefaultConnection"] = "Host=localhost;Database=orbit;Username=orbit";
        typeof(Orbit.Api.Extensions.ServiceCollectionExtensions)
            .GetMethod("AddBackgroundServices", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [builder]);

        builder.Services.Should().ContainSingle(d => d.ServiceType == typeof(SendFirstHabitNudgeJob)
            && d.ImplementationType == typeof(SendFirstHabitNudgeJob) && d.Lifetime == ServiceLifetime.Scoped);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RetriedTransaction_ClearsEarlierOutcomeWhenAccountBecomesIneligible(bool quietFirstAttempt)
    {
        var user = User.Create("Person", "person@example.com").Value;
        var users = Substitute.For<IGenericRepository<User>>();
        users.FindOneTrackedIgnoringFiltersAsync(Arg.Any<Expression<Func<User, bool>>>(), Arg.Any<CancellationToken>()).Returns(user);
        var subscriptions = Substitute.For<IGenericRepository<PushSubscription>>();
        subscriptions.FindAsync(Arg.Any<Expression<Func<PushSubscription, bool>>>(), Arg.Any<CancellationToken>())
            .Returns([PushSubscription.Create(user.Id, "token", PushSubscription.FcmSentinel, "secret").Value]);
        var work = Substitute.For<IUnitOfWork>();
        work.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            await call.Arg<Func<CancellationToken, Task>>()(CancellationToken.None);
            user.Deactivate(Afternoon.UtcDateTime.AddDays(30));
            await call.Arg<Func<CancellationToken, Task>>()(CancellationToken.None);
        });
        var job = new SendFirstHabitNudgeJob(users, Substitute.For<IGenericRepository<Habit>>(), subscriptions,
            Substitute.For<IGenericRepository<Notification>>(), _push, _jobs, _analytics,
            new FakeTimeProvider(quietFirstAttempt ? Utc(21, 1, 0) : Afternoon), NullLogger<SendFirstHabitNudgeJob>.Instance, work);

        await job.ExecuteAsync(user.Id);

        _jobs.ReceivedCalls().Should().BeEmpty();
        _push.ReceivedCalls().Should().BeEmpty();
        _analytics.ReceivedCalls().Should().BeEmpty();
    }

    [PostgresTheory]
    [InlineData("en", EnglishBody, "android,ios,web,windows")]
    [InlineData("pt-BR", PortugueseBody, "macos,web")]
    public Task TwoRuns_SendOneMessageInTheLanguageOfThePerson(string language, string body, string platform) =>
        PostgresTestDatabase.WithDatabase(async db =>
        {
            var user = await SeedAsync(db, language);
            await AddHabitAsync(db, await SeedNeighbourAsync(db));
            var job = CreateJob(db, Afternoon);

            await job.ExecuteAsync(user.Id);
            await job.ExecuteAsync(user.Id);

            await _push.Received(1).SendToUserAsync(user.Id, "Orbit", body, "/", Arg.Any<CancellationToken>());
            var row = (await db.Notifications.AsNoTracking().ToListAsync()).Should().ContainSingle().Subject;
            (row.UserId, row.Title, row.Body, row.Url).Should().Be((user.Id, "Orbit", body, "/"));
            var saved = await db.Users.AsNoTracking().SingleAsync(account => account.Id == user.Id);
            saved.FirstHabitNudgeSentAtUtc.Should().Be(Afternoon.UtcDateTime);
            saved.SignupCompletedAtUtc.Should().BeNull();
            _analytics.Received(1).CaptureUserEvent(user.Id, "first_habit_nudge_sent", "Free",
                Arg.Is<IReadOnlyDictionary<string, object>>(properties => (string)properties["platform"] == platform));
            _jobs.ReceivedCalls().Should().BeEmpty();
        });

    [PostgresTheory]
    [InlineData("a habit")]
    [InlineData("a deleted habit")]
    [InlineData("a deactivated account")]
    [InlineData("a missing account")]
    [InlineData("the switch off")]
    [InlineData("no device")]
    [InlineData("an earlier send")]
    public Task AReasonToSendNothing_SendsNothing(string reason) => PostgresTestDatabase.WithDatabase(async db =>
    {
        var user = await SeedAsync(db, "en", withDevices: reason != "no device");
        await SeedNeighbourAsync(db);
        var tracked = await db.Users.SingleAsync(account => account.Id == user.Id);
        if (reason is "a habit" or "a deleted habit")
            await AddHabitAsync(db, user, deleted: reason == "a deleted habit");
        if (reason == "a deactivated account")
            tracked.Deactivate(Afternoon.UtcDateTime.AddDays(30));
        if (reason == "the switch off")
            tracked.SetProactiveAiEnabled(false);
        if (reason == "an earlier send")
            tracked.MarkFirstHabitNudgeSent(Afternoon.UtcDateTime.AddHours(-1));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await CreateJob(db, Afternoon).ExecuteAsync(reason == "a missing account" ? Guid.NewGuid() : user.Id);

        _push.ReceivedCalls().Should().BeEmpty();
        _analytics.ReceivedCalls().Should().BeEmpty();
        _jobs.ReceivedCalls().Should().BeEmpty();
        (await db.Notifications.CountAsync()).Should().Be(0);
    });

    [PostgresTheory]
    [InlineData(1, 0)]
    [InlineData(2, 30)]
    [InlineData(3, 0)]
    [InlineData(10, 59)]
    public Task QuietHours_MoveTheMessageToNineLocalTime(int hour, int minute) =>
        PostgresTestDatabase.WithDatabase(async db =>
        {
            var user = await SeedAsync(db, "en");
            await CreateJob(db, Utc(21, hour, minute)).ExecuteAsync(user.Id);

            _push.ReceivedCalls().Should().BeEmpty();
            var deferred = _jobs.ReceivedCalls().Should().ContainSingle().Subject.GetArguments();
            var job = deferred[0].Should().BeOfType<Job>().Subject;
            job.Type.Should().Be(typeof(SendFirstHabitNudgeJob));
            job.Args.Should().Equal(user.Id);
            deferred[1].Should().BeOfType<ScheduledState>().Which.EnqueueAt.Should().Be(NextMorning.UtcDateTime);

            await CreateJob(db, NextMorning).ExecuteAsync(user.Id);

            await _push.Received(1).SendToUserAsync(user.Id, "Orbit", EnglishBody, "/", Arg.Any<CancellationToken>());
        });

    [PostgresTheory]
    [InlineData(20, 11, 0)]
    [InlineData(21, 0, 59)]
    public Task TheEdgesOfTheDay_SendAtOnce(int day, int hour, int minute) =>
        PostgresTestDatabase.WithDatabase(async db =>
        {
            var user = await SeedAsync(db, "en");

            await CreateJob(db, Utc(day, hour, minute)).ExecuteAsync(user.Id);

            await _push.Received(1).SendToUserAsync(user.Id, "Orbit", EnglishBody, "/", Arg.Any<CancellationToken>());
            _jobs.ReceivedCalls().Should().BeEmpty();
        });

    [PostgresFact]
    public Task AFailedSend_IsNotRepeatedByTheRetry() => PostgresTestDatabase.WithDatabase(async db =>
    {
        var user = await SeedAsync(db, "en");
        _push.SendToUserAsync(user.Id, "Orbit", EnglishBody, "/", Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("Push unavailable"));
        var job = CreateJob(db, Afternoon);

        await job.Invoking(run => run.ExecuteAsync(user.Id)).Should().ThrowAsync<InvalidOperationException>();
        await job.ExecuteAsync(user.Id);

        _push.ReceivedCalls().Should().ContainSingle();
    });

    private static DateTimeOffset Utc(int day, int hour, int minute) => new(2026, 12, day, hour, minute, 0, TimeSpan.Zero);

    private static async Task<User> SeedAsync(OrbitDbContext db, string language, bool withDevices = true,
        string email = "person@example.com")
    {
        var user = User.Create("Person", email).Value;
        user.SetLanguage(language);
        user.SetTimeZone("America/Sao_Paulo").IsSuccess.Should().BeTrue();
        db.Users.Add(user);
        if (withDevices)
        {
            db.PushSubscriptions.Add(PushSubscription.Create(user.Id, $"https://fcm.googleapis.com/fcm/send/{email}", "key", "secret").Value);
            if (language == "pt-BR")
            {
                db.PushSubscriptions.Add(PushSubscription.Create(user.Id, $"mac-{email}", PushSubscription.ApnsSentinel, "secret", "org.useorbit.desktop").Value);
            }
            else
            {
                db.PushSubscriptions.Add(PushSubscription.Create(user.Id, $"token-{email}", PushSubscription.FcmSentinel, "secret").Value);
                db.PushSubscriptions.Add(PushSubscription.Create(user.Id, $"tablet-{email}", PushSubscription.FcmSentinel, "secret").Value);
                db.PushSubscriptions.Add(PushSubscription.Create(user.Id, $"https://wns2.notify.windows.com/w/?token={email}",
                    PushSubscription.WnsSentinel, "secret", deviceId: Guid.NewGuid()).Value);
                db.PushSubscriptions.Add(PushSubscription.Create(user.Id, $"phone-{email}", PushSubscription.ApnsSentinel, "secret").Value);
            }
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return user;
    }

    private static Task<User> SeedNeighbourAsync(OrbitDbContext db) =>
        SeedAsync(db, "en", email: "neighbour@example.com");

    private static async Task AddHabitAsync(OrbitDbContext db, User user, bool deleted = false)
    {
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, user.Id, "Read",
            FrequencyUnit.Day, 1, new DateOnly(2026, 12, 20))).Value;
        if (deleted)
            habit.SoftDelete(Afternoon.UtcDateTime);
        db.Habits.Add(habit);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    private SendFirstHabitNudgeJob CreateJob(OrbitDbContext db, DateTimeOffset now) => new(
        new GenericRepository<User>(db),
        new GenericRepository<Habit>(db),
        new GenericRepository<PushSubscription>(db),
        new GenericRepository<Notification>(db),
        _push,
        _jobs,
        _analytics,
        new FakeTimeProvider(now),
        NullLogger<SendFirstHabitNudgeJob>.Instance,
        new UnitOfWork(db, new DatabaseConnectionSettings()));
}
