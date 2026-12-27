using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;
using Orbit.Application.Common;
using Orbit.Application.Goals.Services;
using Orbit.Application.Habits.Commands;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Services;

namespace Orbit.Infrastructure.Tests.Persistence;

/// <summary>
/// A bulk skip with a chosen day sends each selected habit to that day one time and keeps its pattern.
/// Today is Wednesday 2026-12-16 and the chosen day is Monday 2026-12-21.
/// </summary>
public class BulkSkipMoveRoundTripTests
{
    private static readonly DateOnly Today = new(2026, 12, 16);
    private static readonly DateOnly Monday = new(2026, 12, 21);
    private static readonly DateOnly NextWednesday = new(2026, 12, 23);

    [Fact]
    public async Task EachRowOfTheTable_OnSqlite()
    {
        using var factory = new SqliteOrbitDbContextFactory();
        await RunTable(factory.Context);
    }

    [PostgresFact]
    public Task EachRowOfTheTable_OnPostgres() => PostgresTestDatabase.WithDatabase(RunTable);

    [Fact]
    public async Task UndoOfAMove_RestoresTheHabit_OnSqlite()
    {
        using var factory = new SqliteOrbitDbContextFactory();
        await RunUndo(factory.Context);
    }

    [PostgresFact]
    public Task UndoOfAMove_RestoresTheHabit_OnPostgres() => PostgresTestDatabase.WithDatabase(RunUndo);

    [PostgresFact]
    public Task HundredItemsWithAGeneralAndAnEndedHabit_MoveNinetyEight_OnPostgres() =>
        PostgresTestDatabase.WithDatabase(RunHundred);

    [Fact]
    public async Task HundredItemsWithAGeneralAndAnEndedHabit_MoveNinetyEight_OnSqlite()
    {
        using var factory = new SqliteOrbitDbContextFactory();
        await RunHundred(factory.Context);
    }

    [Fact]
    public async Task HundredMoves_RunTheSameCommandsAsHundredSkips()
    {
        var skips = await CountCommands(100, toDate: null);
        var moves = await CountCommands(100, toDate: Monday);

        moves.Should().Be(skips);
    }

    [Fact]
    public void Fingerprint_HoldsTheChosenDay_FitsProcessedRequestsAtMaxBatch_AndStaysTheSameWithoutIt()
    {
        var id = Guid.NewGuid();
        var skip = new BulkSkipHabitsCommand(Guid.NewGuid(), [new BulkSkipItem(id)]);
        var toMonday = new BulkSkipHabitsCommand(skip.UserId, [new BulkSkipItem(id, ToDate: Monday)]);
        var toFriday = new BulkSkipHabitsCommand(skip.UserId, [new BulkSkipItem(id, ToDate: Monday.AddDays(4))]);
        var hundredMoves = new BulkSkipHabitsCommand(skip.UserId,
            [.. Enumerable.Range(0, 100).Select(_ => new BulkSkipItem(Guid.NewGuid(), Today, Guid.NewGuid(), Monday))]);
        var hundredUndos = new BulkUndoSkipHabitsCommand(skip.UserId,
            [.. Enumerable.Range(0, 100).Select(_ => new BulkUndoSkipItem(Guid.NewGuid(), Guid.NewGuid()))]);

        toMonday.IdempotencyFingerprint.Should().NotBe(toFriday.IdempotencyFingerprint);
        toMonday.IdempotencyFingerprint.Should().NotBe(skip.IdempotencyFingerprint);
        skip.IdempotencyFingerprint.Should().NotContain("|to:", "a skip with no chosen day keeps the fingerprint of an old client");
        $"{typeof(BulkSkipHabitsCommand).FullName}:{hundredMoves.IdempotencyFingerprint}".Length.Should().BeLessThanOrEqualTo(256);
        $"{typeof(BulkUndoSkipHabitsCommand).FullName}:{hundredUndos.IdempotencyFingerprint}".Length.Should().BeLessThanOrEqualTo(256);
    }

    private static async Task RunTable(OrbitDbContext db)
    {
        var scenario = new Scenario(db);
        var task = scenario.Add(HabitSchedule.OneTime, null, null, Today.AddDays(-1));
        var daily = scenario.Add(HabitSchedule.Recurring, FrequencyUnit.Day, 1, Today);
        var wednesday = scenario.Add(HabitSchedule.Recurring, FrequencyUnit.Day, 1, Today, [DayOfWeek.Wednesday]);
        var monday = scenario.Add(HabitSchedule.Recurring, FrequencyUnit.Day, 1, Monday, [DayOfWeek.Monday]);
        var flexible = scenario.Add(HabitSchedule.Flexible, FrequencyUnit.Week, 3, Today);
        var ended = scenario.Add(HabitSchedule.Recurring, FrequencyUnit.Day, 1, Today, endDate: Monday.AddDays(-1));
        var general = scenario.Add(HabitSchedule.General, null, null, Today);
        var tooSoon = scenario.Add(HabitSchedule.Recurring, FrequencyUnit.Day, 1, Today);
        var expectedWednesdays = PatternDays(wednesday, Monday);
        var expectedMondays = PatternDays(monday, Monday);

        var result = await scenario.Skip(
            [.. new[] { task, daily, wednesday, monday, flexible, ended, general }.Select(habit => new BulkSkipItem(habit.Id, ToDate: Monday)),
                new BulkSkipItem(tooSoon.Id, ToDate: Today)]);

        result.IsSuccess.Should().BeTrue(result.Error);
        result.Value.Results.Select(item => item.ErrorCode).Should().Equal(
            null, null, null, null, null, DomainErrors.MoveAfterEndDate.Code, DomainErrors.CannotSkipGeneralHabit.Code,
            DomainErrors.MoveDateNotFuture.Code);

        (await scenario.Reload(task.Id)).NextDueDate.Should().Be(Monday);

        var dailyAfter = await scenario.Reload(daily.Id);
        dailyAfter.NextDueDate.Should().Be(Monday);
        Enumerable.Range(1, 4).Select(Today.AddDays)
            .Should().NotContain(date => HabitScheduleService.IsHabitDueOnDate(dailyAfter, date, 1));

        var wednesdayAfter = await scenario.Reload(wednesday.Id);
        wednesdayAfter.MovedOccurrenceDate.Should().Be(Monday);
        wednesdayAfter.NextDueDate.Should().Be(NextWednesday);
        HabitScheduleService.DisplayDueDate(wednesdayAfter).Should().Be(Monday);
        HabitScheduleService.GetScheduledDates(wednesdayAfter, Today.AddDays(1), Monday.AddDays(9))
            .Should().Equal(Monday, NextWednesday, NextWednesday.AddDays(7));
        PatternDays(wednesdayAfter, Monday).Should().Equal(expectedWednesdays);

        var mondayAfter = await scenario.Reload(monday.Id);
        mondayAfter.NextDueDate.Should().Be(Monday);
        mondayAfter.MovedOccurrenceDate.Should().BeNull();
        PatternDays(mondayAfter, Monday).Should().Equal(expectedMondays);

        var flexibleAfter = await scenario.Reload(flexible.Id);
        flexibleAfter.NextDueDate.Should().Be(Monday);
        flexibleAfter.Logs.Should().BeEmpty("the move uses none of the 3 times");
        HabitScheduleService.IsHabitDueOnDate(flexibleAfter, Monday.AddDays(-1), 1).Should().BeFalse();

        var endedAfter = await scenario.Reload(ended.Id);
        (endedAfter.NextDueDate, endedAfter.MovedOccurrenceDate).Should().Be((Today, (DateOnly?)null));
        (await scenario.Reload(general.Id)).NextDueDate.Should().Be(Today);
        (await scenario.Reload(tooSoon.Id)).NextDueDate.Should().Be(Today);
    }

    private static async Task RunUndo(OrbitDbContext db)
    {
        var scenario = new Scenario(db);
        var wednesday = scenario.Add(HabitSchedule.Recurring, FrequencyUnit.Day, 1, Today, [DayOfWeek.Wednesday]);
        var task = scenario.Add(HabitSchedule.OneTime, null, null, Today);
        await scenario.Prepare();
        var before = await scenario.Reload(wednesday.Id);
        var skipIds = new[] { Guid.NewGuid(), Guid.NewGuid() };

        var moved = await scenario.Skip(new BulkSkipItem(wednesday.Id, SkipId: skipIds[0], ToDate: Monday),
            new BulkSkipItem(task.Id, SkipId: skipIds[1], ToDate: Monday));
        moved.Value.Results.Should().OnlyContain(item => item.Status == BulkItemStatus.Success);
        (await scenario.Reload(wednesday.Id)).MovedOccurrenceDate.Should().Be(Monday);

        var undone = await scenario.Undo((wednesday.Id, skipIds[0]), (task.Id, skipIds[1]));

        undone.IsSuccess.Should().BeTrue(undone.Error);
        undone.Value.Results.Should().OnlyContain(item => item.Status == BulkItemStatus.Success);
        var after = await scenario.Reload(wednesday.Id);
        (after.NextDueDate, after.ScheduledStartDate, after.MovedOccurrenceDate, after.IsCompleted)
            .Should().Be((before.NextDueDate, before.ScheduledStartDate, before.MovedOccurrenceDate, before.IsCompleted));
        (await scenario.Reload(task.Id)).NextDueDate.Should().Be(Today);
    }

    private static async Task RunHundred(OrbitDbContext db)
    {
        var scenario = new Scenario(db);
        var habits = Enumerable.Range(0, 98)
            .Select(index => scenario.Add(HabitSchedule.Recurring, FrequencyUnit.Day, 1, Today, [DayOfWeek.Wednesday]))
            .ToList();
        var general = scenario.Add(HabitSchedule.General, null, null, Today);
        var ended = scenario.Add(HabitSchedule.Recurring, FrequencyUnit.Day, 1, Today, endDate: Monday.AddDays(-1));
        habits.Insert(40, general);
        habits.Insert(70, ended);

        var result = await scenario.Skip([.. habits.Select(habit => new BulkSkipItem(habit.Id, ToDate: Monday))]);

        result.Value.Results.Count(item => item.Status == BulkItemStatus.Success).Should().Be(98);
        result.Value.Results[40].ErrorCode.Should().Be(DomainErrors.CannotSkipGeneralHabit.Code);
        result.Value.Results[70].ErrorCode.Should().Be(DomainErrors.MoveAfterEndDate.Code);
        var saved = await db.Habits.AsNoTracking().Where(habit => habit.MovedOccurrenceDate == Monday).CountAsync();
        saved.Should().Be(98);
    }

    private static async Task<(int Selects, int Writes)> CountCommands(int count, DateOnly? toDate)
    {
        var counter = new CountingDbCommandInterceptor();
        using var factory = new SqliteOrbitDbContextFactory(counter);
        var scenario = new Scenario(factory.Context);
        var habits = Enumerable.Range(0, count)
            .Select(_ => scenario.Add(HabitSchedule.Recurring, FrequencyUnit.Day, 1, Today, [DayOfWeek.Wednesday]))
            .ToList();
        await scenario.Prepare();
        counter.Reset();

        var result = await scenario.Skip([.. habits.Select(habit => new BulkSkipItem(habit.Id, ToDate: toDate))]);

        result.Value.Results.Should().OnlyContain(item => item.Status == BulkItemStatus.Success);
        return (counter.SelectCommandCount, counter.WriteCommandCount);
    }

    private static List<DateOnly> PatternDays(Habit habit, DateOnly after) =>
        [.. Enumerable.Range(1, 60).Select(after.AddDays).Where(date => HabitScheduleService.IsHabitDueOnDate(habit, date, 1))];

    private sealed class Scenario
    {
        private readonly OrbitDbContext _db;
        private readonly MemoryCache _memory = new(new MemoryCacheOptions());
        private readonly IUserDateService _dates = Substitute.For<IUserDateService>();
        private readonly User _user = User.Create("Move user", $"move-{Guid.NewGuid():N}@example.com").Value;

        public Scenario(OrbitDbContext db)
        {
            _db = db;
            _db.Add(_user);
            _dates.GetUserTodayAsync(_user.Id, Arg.Any<CancellationToken>()).Returns(Today);
            _dates.GetUserWeekStartDayAsync(_user.Id, Arg.Any<CancellationToken>()).Returns(1);
        }

        public Habit Add(HabitSchedule schedule, FrequencyUnit? unit, int? quantity, DateOnly due,
            IReadOnlyList<DayOfWeek>? days = null, DateOnly? endDate = null)
        {
            var habit = Habit.Create(new HabitCreateParams(schedule, _user.Id, "Habit", unit, quantity, due,
                Days: days, EndDate: endDate, CreatedAtUtc: DateTime.UtcNow.AddDays(-30))).Value;
            _db.Add(habit);
            return habit;
        }

        public async Task Prepare()
        {
            await _db.SaveChangesAsync();
            _db.ChangeTracker.Clear();
        }

        public async Task<Result<BulkSkipResult>> Skip(params BulkSkipItem[] items)
        {
            await Prepare();
            var handler = new BulkSkipHabitsCommandHandler(new GenericRepository<Habit>(_db), new GenericRepository<HabitLog>(_db),
                _dates, new UnitOfWork(_db, new DatabaseConnectionSettings()), _memory,
                new GenericRepository<Notification>(_db), new GenericRepository<HabitSkipUndo>(_db));
            var result = await handler.Handle(new BulkSkipHabitsCommand(_user.Id, items), default);
            _db.ChangeTracker.Clear();
            return result;
        }

        public async Task<Result<BulkUndoSkipResult>> Undo(params (Guid HabitId, Guid SkipId)[] items)
        {
            await Prepare();
            var habits = new GenericRepository<Habit>(_db);
            var users = new GenericRepository<User>(_db);
            var work = new UnitOfWork(_db, new DatabaseConnectionSettings());
            var goals = new GoalCompletionService(new GenericRepository<Goal>(_db), Substitute.For<IGamificationService>(), work, _dates);
            var gate = new PayGateService(habits, users, new AppConfigService(_db, _memory), _dates, Substitute.For<IFeatureFlagService>());
            var repositories = new SkipHabitRepositories(habits, new GenericRepository<HabitLog>(_db),
                new GenericRepository<HabitSkipUndo>(_db), new GenericRepository<Notification>(_db));
            var handler = new BulkUndoSkipHabitsCommandHandler(repositories, _dates, goals, gate, work,
                new HabitSkipUndoWriter(_db), _memory);
            var result = await handler.Handle(
                new BulkUndoSkipHabitsCommand(_user.Id, [.. items.Select(item => new BulkUndoSkipItem(item.HabitId, item.SkipId))]), default);
            _db.ChangeTracker.Clear();
            return result;
        }

        public async Task<Habit> Reload(Guid id)
        {
            _db.ChangeTracker.Clear();
            return await _db.Habits.IgnoreQueryFilters().AsNoTracking()
                .Include(habit => habit.Logs).SingleAsync(habit => habit.Id == id);
        }
    }
}
