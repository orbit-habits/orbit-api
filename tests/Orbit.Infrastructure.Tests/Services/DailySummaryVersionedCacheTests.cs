using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Orbit.Application.Common;
using Orbit.Application.Habits.Queries;
using Orbit.Application.Habits.Services;
using Orbit.Application.Tags.Commands;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Services;
using Orbit.Infrastructure.Tests.Controllers;
using Orbit.Infrastructure.Tests.Persistence;

namespace Orbit.Infrastructure.Tests.Services;

public sealed class DailySummaryVersionedCacheTests : IDisposable
{
    private static readonly DateOnly Today = new(2026, 6, 30);
    private readonly CountingDbCommandInterceptor counter = new();
    private readonly SqliteOrbitDbContextFactory factory;
    private readonly User user = User.Create("Summary", "summary-cache@example.com").Value;
    private readonly ServiceProvider provider;
    private Func<Task>? duringCall;
    private int calls;

    public DailySummaryVersionedCacheTests()
    {
        factory = new(counter);
        var dates = Substitute.For<IUserDateService>();
        dates.GetUserTodayAsync(user.Id, Arg.Any<CancellationToken>()).Returns(Today);
        dates.GetUserWeekStartDayAsync(user.Id, Arg.Any<CancellationToken>()).Returns(1);
        var summaries = Substitute.For<ISummaryService>();
        summaries.GenerateSummaryAsync(Arg.Any<IEnumerable<Habit>>(), Arg.Any<DailySummaryContext>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var nextStep = DailySummaryPendingProjection.SelectNextStep(call.Arg<DailySummaryContext>().PendingHabits);
                var text = $"{nextStep?.Title ?? "Closed"} {++calls}";
                if (duringCall is { } change)
                {
                    duringCall = null;
                    await change();
                }
                return Result.Success(new DailySummaryContent(text, string.Empty));
            });
        provider = RealMediator.Create(services =>
        {
            services.AddScoped(_ => factory.CreateContext());
            services.AddScoped(typeof(IGenericRepository<>), typeof(GenericRepository<>));
            services.AddSingleton(new DatabaseConnectionSettings());
            services.AddScoped<IUnitOfWork, UnitOfWork>();
            services.AddSingleton(_ => new MemoryCache(new MemoryCacheOptions()));
            services.AddScoped<IUserCacheVersions, UserCacheVersions>();
            services.AddScoped<IMemoryCache, VersionedMemoryCache>();
            services.AddScoped<IHabitScheduleLogReader, HabitScheduleLogReader>();
            services.AddScoped<IHabitSchedulePageLoader, HabitSchedulePageLoader>();
            services.AddScoped<IHabitSummaryLogReader, HabitSummaryLogReader>();
            services.AddScoped<IPayGateService, PayGateService>();
            services.AddSingleton(Substitute.For<IAppConfigService>());
            services.AddSingleton(Substitute.For<IFeatureFlagService>());
            services.AddSingleton(Substitute.For<IRepeatReminderReader>());
            services.AddSingleton(dates);
            services.AddSingleton(summaries);
        });
    }

    [Fact]
    public async Task LogOfAnotherHabit_KeepsTheTextAndMakesNoModelCall()
    {
        var later = Daily("Later", position: 1);
        await SeedAsync(Daily("Step", position: 0), later);
        (await ReadAsync()).Summary.Should().Be("Step 1");

        await WriteAsync(async db => await db.HabitLogs.AddAsync(Log(later, 1)));
        await InvalidateAsync(preserveDailyNarrative: true);

        var summary = await ReadAsync();
        summary.FromCache.Should().BeTrue();
        summary.Summary.Should().Be("Step 1");
        calls.Should().Be(1);
    }

    [Fact]
    public async Task SecondRead_GivesTheSameAnswerAndReadsNoHabitLogTagOrGoal()
    {
        await SeedAsync(Daily("Step", position: 0), Daily("Later", position: 1));
        var first = await ReadAsync();
        counter.Reset();

        var second = await ReadAsync();

        second.FromCache.Should().BeTrue();
        second.Summary.Should().Be(first.Summary);
        second.SourceRevision.Should().Be(first.SourceRevision);
        second.ReadCard.Should().BeEquivalentTo(first.ReadCard);
        counter.Commands.Should().OnlyContain(command =>
            command.Sql.Contains("\"Users\"", StringComparison.Ordinal) || command.Sql.Contains("\"UserCacheVersions\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LogOfAnotherHabit_ShowsInTheCardOfTheSavedText()
    {
        var later = Daily("Later", position: 1);
        await SeedAsync(Daily("Step", position: 0), later);
        (await ReadAsync()).ReadCard!.Done.Should().Be(0);
        await ReadAsync();

        await WriteAsync(async db => await db.HabitLogs.AddAsync(Log(later, 1)));

        var summary = await ReadAsync();
        summary.FromCache.Should().BeTrue();
        summary.ReadCard!.Done.Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TagOfAHabit_ShowsInTheCardOfTheSavedText(bool added)
    {
        var tag = Tag.Create(user.Id, "Health", "#00FF00").Value;
        var step = Daily("Step", position: 0);
        if (!added) step.AddTag(tag);
        else factory.Context.Tags.Add(tag);
        await SeedAsync(step);
        TagNames(await ReadAsync()).Should().HaveCount(added ? 0 : 1);

        await WriteAsync(async db =>
        {
            var config = Substitute.For<IAppConfigService>();
            config.GetAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(call => call.ArgAt<int>(1));
            var result = await new AssignTagsCommandHandler(new GenericRepository<Habit>(db), new GenericRepository<Tag>(db), config,
                new UnitOfWork(db, new DatabaseConnectionSettings())).Handle(new(user.Id, step.Id, added ? [tag.Id] : []), default);
            result.IsSuccess.Should().BeTrue(result.Error);
        });

        TagNames(await ReadAsync()).Should().HaveCount(added ? 1 : 0);
    }

    [Theory]
    [InlineData("title", false, "Changed 2")]
    [InlineData("title", true, "Changed 2")]
    [InlineData("parent title", false, "Step 2")]
    [InlineData("parent title", true, "Step 2")]
    [InlineData("due time", false, "Step 2")]
    [InlineData("due time", true, "Step 2")]
    [InlineData("delete", false, "Routine 2")]
    [InlineData("delete", true, "Routine 2")]
    public async Task ChangedNextStep_MakesANewText(string change, bool whileTheModelWrites, string expected)
    {
        var routine = Daily("Routine", position: 0);
        var step = Daily("Step", position: 0, parentId: routine.Id);
        await SeedAsync(routine, step, Daily("Later", position: 1));
        Task ChangeAsync() => WriteAsync(async db =>
        {
            var changedId = change == "parent title" ? routine.Id : step.Id;
            var habit = await db.Habits.SingleAsync(row => row.Id == changedId);
            if (change == "delete") habit.SoftDelete();
            else Update(habit, change == "due time" ? habit.Title : "Changed", change == "due time" ? new TimeOnly(10, 0) : null);
        });
        if (whileTheModelWrites)
            duringCall = async () =>
            {
                await ChangeAsync();
                await InvalidateAsync(preserveDailyNarrative: false);
            };

        (await ReadAsync()).Summary.Should().Be("Step 1");
        if (!whileTheModelWrites) await ChangeAsync();

        (await ReadAsync()).Summary.Should().Be(expected);
        (await ReadAsync()).FromCache.Should().BeTrue();
    }

    [Fact]
    public async Task EachWayToCloseTheDay_GetsItsOwnText()
    {
        var gym = Flexible("Gym");
        var run = Flexible("Run");
        var smoking = Daily("Smoking", position: 2, badHabit: true);
        await SeedAsync(gym, run, smoking);

        (await ReadAfterLogsAsync(Log(gym, 0), Log(run, 0))).Should().Be("Closed 1");
        (await ReadAfterLogsAsync(Log(gym, 1), Log(run, 1))).Should().Be("Closed 2");
        (await ReadAfterLogsAsync(Log(gym, 1), Log(run, 0))).Should().Be("Closed 3");
        (await ReadAfterLogsAsync(Log(gym, 1), Log(run, 1), Log(smoking, 1))).Should().Be("Closed 4");
    }

    [Fact]
    public async Task NewDayPart_MakesANewText()
    {
        await SeedAsync(Daily("Step", position: 0));
        (await ReadAsync()).Summary.Should().Be("Step 1");

        await WriteAsync(async db => (await db.Users.SingleAsync()).SetTimeZone(ZoneAtHour(13)));

        (await ReadAsync()).Summary.Should().Be("Step 2");
    }

    [Fact]
    public async Task EachLanguage_KeepsItsOwnText()
    {
        await SeedAsync(Daily("Step", position: 0));

        (await ReadAsync("en")).Summary.Should().Be("Step 1");
        (await ReadAsync("pt-BR")).Summary.Should().Be("Step 2");
        (await ReadAsync("en")).Summary.Should().Be("Step 1");
    }

    [Fact]
    public async Task Edit_RemovesTheSavedText()
    {
        var later = Daily("Later", position: 1);
        await SeedAsync(Daily("Step", position: 0), later);
        (await ReadAsync()).Summary.Should().Be("Step 1");

        await WriteAsync(async db => Update(await db.Habits.SingleAsync(row => row.Id == later.Id), "Changed", dueTime: null));
        await InvalidateAsync(preserveDailyNarrative: false);

        (await ReadAsync()).Summary.Should().Be("Step 2");
    }

    public void Dispose()
    {
        provider.Dispose();
        factory.Dispose();
    }

    private Habit Daily(string title, int position, Guid? parentId = null, bool badHabit = false) =>
        Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, user.Id, title, FrequencyUnit.Day, 1, Today,
            ParentHabitId: parentId, IsBadHabit: badHabit, Position: position)).Value;

    private Habit Flexible(string title) =>
        Habit.Create(new HabitCreateParams(HabitSchedule.Flexible, user.Id, title, FrequencyUnit.Week, 1, Today)).Value;

    private static HabitLog Log(Habit habit, int value) =>
        HabitLog.FromScheduleRead(Guid.NewGuid(), habit.Id, Today, value, 0, DateTime.UtcNow);

    private static void Update(Habit habit, string title, TimeOnly? dueTime) =>
        habit.Update(new HabitUpdateParams(HabitSchedule.Recurring, title, null, FrequencyUnit.Day, 1, null, false, Today,
            DueTime: dueTime, UserToday: Today)).IsSuccess.Should().BeTrue();

    private static string ZoneAtHour(int hour)
    {
        var offset = (hour - DateTime.UtcNow.Hour + 36) % 24 - 12;
        return offset switch
        {
            0 => "Etc/GMT",
            > 0 => $"Etc/GMT-{offset}",
            _ => $"Etc/GMT+{-offset}"
        };
    }

    private async Task SeedAsync(params Habit[] habits)
    {
        user.GrantLifetimePro();
        user.SetTimeZone(ZoneAtHour(8)).IsSuccess.Should().BeTrue();
        factory.Context.Users.Add(user);
        factory.Context.Habits.AddRange(habits);
        await factory.Context.SaveChangesAsync();
    }

    private async Task WriteAsync(Func<OrbitDbContext, Task> write)
    {
        using var db = factory.CreateContext();
        await write(db);
        await db.SaveChangesAsync();
    }

    private static IEnumerable<string> TagNames(DailySummaryResponse summary) =>
        summary.ReadCard!.Rows!.SelectMany(row => row.Tags ?? []).Select(tag => tag.Name);

    private async Task InvalidateAsync(bool preserveDailyNarrative)
    {
        await using var scope = provider.CreateAsyncScope();
        await CacheInvalidationHelper.InvalidateUserAiCachesAsync(
            scope.ServiceProvider.GetRequiredService<IMemoryCache>(), user.Id, Today, preserveDailyNarrative);
    }

    private async Task<string> ReadAfterLogsAsync(params HabitLog[] logs)
    {
        await WriteAsync(async db =>
        {
            await db.HabitLogs.ExecuteDeleteAsync();
            db.HabitLogs.AddRange(logs);
        });
        await InvalidateAsync(preserveDailyNarrative: true);
        return (await ReadAsync()).Summary;
    }

    private async Task<DailySummaryResponse> ReadAsync(string language = "en")
    {
        await using var scope = provider.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<IMediator>().Send(
            new GetDailySummaryQuery(user.Id, Today, Today, language, ReconcileAchievements: false));
        result.IsSuccess.Should().BeTrue(result.Error);
        return result.Value;
    }
}
