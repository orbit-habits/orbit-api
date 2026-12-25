using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Orbit.Application.Habits.Queries;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Tests.Persistence;

public class HabitScheduleReadTripTests
{
    private static readonly DateOnly Today = new(2026, 6, 30);
    private static readonly DateTime CreatedAtUtc = new(2026, 6, 1, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task NormalRead_SendsSixCommandsAndKeepsTheTagsAndGoalsOfEachHabit()
    {
        var counter = new CountingDbCommandInterceptor();
        using var factory = new SqliteOrbitDbContextFactory(counter);
        var user = AddUser(factory.Context);
        var first = CreateHabit(user, "First", position: 0);
        var second = CreateHabit(user, "Second", position: 1);
        var plain = CreateHabit(user, "Plain", position: 2);
        var tag = Tag.Create(user.Id, "Shared", "#fff").Value;
        var goal = Goal.Create(user.Id, "Goal", 10m, "reps").Value;
        first.AddTag(tag);
        second.AddTag(tag);
        second.AddGoal(goal);
        factory.Context.Habits.AddRange(first, second, plain);
        await factory.Context.SaveChangesAsync();
        using var db = factory.CreateContext();
        var handler = CreateHandler(db, user.Id, new HabitScheduleLogReader(db));
        counter.Reset();

        var result = await handler.Handle(new GetHabitScheduleQuery(user.Id, Today, Today), default);

        counter.CommandCount.Should().Be(6);
        result.IsSuccess.Should().BeTrue();
        result.Value.Items.Select(item => item.Title).Should().Equal("First", "Second", "Plain");
        result.Value.Items[0].Tags.Should().ContainSingle(item => item.Id == tag.Id);
        result.Value.Items[0].LinkedGoals.Should().BeEmpty();
        result.Value.Items[1].Tags.Should().ContainSingle(item => item.Id == tag.Id);
        result.Value.Items[1].LinkedGoals.Should().ContainSingle(item => item.Id == goal.Id);
        result.Value.Items[2].Tags.Should().BeEmpty();
        result.Value.Items[2].LinkedGoals.Should().BeEmpty();
    }

    [Fact]
    public async Task Pages_OrderEqualPositionsAndCreationTimesById()
    {
        using var factory = new SqliteOrbitDbContextFactory();
        var user = AddUser(factory.Context);
        factory.Context.Habits.AddRange(
            CreateHabit(user, "Fourth", position: 1, id: "90000000-0000-0000-0000-000000000000"),
            CreateHabit(user, "No position", position: null, id: "00000001-0000-0000-0000-000000000000"),
            CreateHabit(user, "First", position: 1, id: "10000000-0000-0000-0000-000000000000"),
            CreateHabit(user, "Later", position: 1, id: "00000002-0000-0000-0000-000000000000", createdAtUtc: CreatedAtUtc.AddMinutes(1)),
            CreateHabit(user, "Fifth", position: 1, id: "f0000000-0000-0000-0000-000000000000"),
            CreateHabit(user, "Second", position: 1, id: "7fffffff-0000-0000-0000-000000000000"),
            CreateHabit(user, "Third", position: 1, id: "80000000-0000-0000-0000-000000000000"));
        await factory.Context.SaveChangesAsync();
        using var db = factory.CreateContext();
        var handler = CreateHandler(db, user.Id, new HabitScheduleLogReader(db));
        var titles = new List<string>();

        for (var page = 1; page <= 3; page++)
        {
            var result = await handler.Handle(new GetHabitScheduleQuery(user.Id, Today, Today, Page: page, PageSize: 3), default);
            result.Value.TotalPages.Should().Be(3);
            titles.AddRange(result.Value.Items.Select(item => item.Title));
        }

        titles.Should().Equal("First", "Second", "Third", "Fourth", "Fifth", "Later", "No position");
    }

    [Theory]
    [InlineData("none", 1)]
    [InlineData("completed", 0)]
    [InlineData("frequency", 0)]
    [InlineData("tag", 0)]
    public async Task StaleBadHabit_AdvancesWithAndWithoutAFilter(string filter, int expectedItems)
    {
        using var factory = new SqliteOrbitDbContextFactory();
        var user = AddUser(factory.Context);
        factory.Context.Habits.Add(Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, user.Id, "Smoking",
            FrequencyUnit.Day, 1, Today.AddDays(-5), IsBadHabit: true)).Value);
        await factory.Context.SaveChangesAsync();
        using var db = factory.CreateContext();
        var handler = CreateHandler(db, user.Id, new HabitScheduleLogReader(db));
        var request = new GetHabitScheduleQuery(user.Id, Today, Today);
        request = filter switch
        {
            "completed" => request with { IsCompleted = true },
            "frequency" => request with { FrequencyUnitFilter = "Week" },
            "tag" => request with { TagIds = [Guid.NewGuid()] },
            _ => request
        };

        var result = await handler.Handle(request, default);

        result.IsSuccess.Should().BeTrue();
        result.Value.Items.Should().HaveCount(expectedItems);
        result.Value.Items.Where(item => item.DueDate != Today || item.IsOverdue).Should().BeEmpty();
        using var read = factory.CreateContext();
        (await read.Habits.AsNoTracking().SingleAsync()).NextDueDate.Should().Be(Today);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HabitDeletedBetweenTheReads_DoesNotShow(bool dated)
    {
        using var factory = new SqliteOrbitDbContextFactory();
        var user = AddUser(factory.Context);
        var kept = CreateHabit(user, "Kept", position: 0);
        var deleted = CreateHabit(user, "Deleted", position: 1);
        factory.Context.Habits.AddRange(kept, deleted);
        await factory.Context.SaveChangesAsync();
        using var db = factory.CreateContext();
        var logs = Substitute.For<IHabitScheduleLogReader>();
        logs.ReadDaysAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<DateOnly>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await db.Habits.Where(habit => habit.Id == deleted.Id)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(habit => habit.IsDeleted, true));
                return (IReadOnlyList<HabitScheduleLogDay>)[];
            });
        var request = dated ? new GetHabitScheduleQuery(user.Id, Today, Today) : new GetHabitScheduleQuery(user.Id);

        var result = await CreateHandler(db, user.Id, logs).Handle(request, default);

        result.IsSuccess.Should().BeTrue();
        result.Value.Items.Should().ContainSingle().Which.Id.Should().Be(kept.Id);
    }

    private static User AddUser(OrbitDbContext db)
    {
        var user = User.Create("Schedule User", "schedule-trips@example.com").Value;
        db.Users.Add(user);
        return user;
    }

    private static Habit CreateHabit(User user, string title, int? position, string? id = null, DateTime? createdAtUtc = null)
    {
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, user.Id, title, FrequencyUnit.Day, 1, Today,
            Position: position, CreatedAtUtc: createdAtUtc ?? CreatedAtUtc)).Value;
        if (id is not null)
            typeof(Habit).GetProperty(nameof(Habit.Id))!.SetValue(habit, Guid.Parse(id));
        return habit;
    }

    private static GetHabitScheduleQueryHandler CreateHandler(OrbitDbContext db, Guid userId, IHabitScheduleLogReader logs)
    {
        var dates = Substitute.For<IUserDateService>();
        dates.GetUserTodayAsync(userId, Arg.Any<CancellationToken>()).Returns(Today);
        dates.GetUserWeekStartDayAsync(userId, Arg.Any<CancellationToken>()).Returns(1);
        return new GetHabitScheduleQueryHandler(new GenericRepository<Habit>(db), logs, new HabitSchedulePageLoader(db),
            dates, new UnitOfWork(db, new DatabaseConnectionSettings()), Substitute.For<IRepeatReminderReader>());
    }
}
