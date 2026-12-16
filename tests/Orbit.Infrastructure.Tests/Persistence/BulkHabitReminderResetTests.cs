using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Orbit.Application.Common;
using Orbit.Application.Habits.Commands;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Tests.Persistence;

public class BulkHabitReminderResetTests
{
    private static readonly DateOnly Today = new(2026, 6, 1);
    private static readonly TimeOnly NineAm = new(9, 0);

    public static TheoryData<string> ReminderChanges => new() { "due-time", "reminder-switch", "reminder-times" };

    private static BulkHabitChanges ChangeFor(string kind) => kind switch
    {
        "due-time" => new(HasDueTime: true, DueTime: new TimeOnly(18, 0)),
        "reminder-switch" => new(HasReminderEnabled: true, ReminderEnabled: false),
        _ => new(HasReminderTimes: true, ReminderTimes: [30]),
    };

    [Theory]
    [MemberData(nameof(ReminderChanges))]
    public async Task PerHabitUpdate_ClearsTodaySentRemindersOfEachChangedHabitWithOneRead(string kind)
    {
        await using var run = await Seed(habitCount: 3);

        var result = await run.Handler.Handle(BulkUpdateHabitsCommand.ForItems(run.UserId,
            run.Changed.Select(id => new BulkHabitItemChanges(id, ChangeFor(kind))).ToList()), default);

        result.IsSuccess.Should().BeTrue();
        result.Value.AppliedCount.Should().Be(3);
        run.SentReminderCommands().Count(command => command.IsSelect).Should().Be(1);
        await run.AssertOnlyTodayOfChangedRemindersGone();
    }

    [Theory]
    [MemberData(nameof(ReminderChanges))]
    public async Task FilterUpdate_ClearsTodaySentRemindersOfEachChangedHabitWithOneRead(string kind)
    {
        await using var run = await Seed(habitCount: 3);

        var result = await run.Handler.Handle(
            new BulkUpdateHabitsCommand(run.UserId, new(false, run.Changed.ToList()), ChangeFor(kind)), default);

        result.IsSuccess.Should().BeTrue();
        result.Value.AppliedCount.Should().Be(3);
        run.SentReminderCommands().Count(command => command.IsSelect).Should().Be(1);
        await run.AssertOnlyTodayOfChangedRemindersGone();
    }

    [Fact]
    public async Task PerHabitUpdate_ReadsTheSentRemindersOnceForThirtyChangedHabits()
    {
        await using var run = await Seed(habitCount: 30);

        var result = await run.Handler.Handle(BulkUpdateHabitsCommand.ForItems(run.UserId,
            run.Changed.Select(id => new BulkHabitItemChanges(id, ChangeFor("due-time"))).ToList()), default);

        result.Value.AppliedCount.Should().Be(30);
        run.SentReminderCommands().Count(command => command.IsSelect).Should().Be(1);
    }

    [Fact]
    public async Task PerHabitUpdate_KeepsSentRemindersWhenNoReminderFieldChanges()
    {
        await using var run = await Seed(habitCount: 2);

        var result = await run.Handler.Handle(BulkUpdateHabitsCommand.ForItems(run.UserId,
            run.Changed.Select(id => new BulkHabitItemChanges(id, new(HasTitle: true, Title: "Renamed"))).ToList()), default);

        result.IsSuccess.Should().BeTrue();
        run.SentReminderCommands().Should().BeEmpty();
        (await run.Db.SentReminders.AsNoTracking().CountAsync()).Should().Be(2 * 2 + 1);
    }

    [Fact]
    public async Task PerHabitUpdate_KeepsSentRemindersWhenTheReminderFieldsKeepTheirValue()
    {
        await using var run = await Seed(habitCount: 2);

        var result = await run.Handler.Handle(BulkUpdateHabitsCommand.ForItems(run.UserId,
            run.Changed.Select(id => new BulkHabitItemChanges(id, new(HasDueTime: true, DueTime: NineAm))).ToList()), default);

        result.IsSuccess.Should().BeTrue();
        run.SentReminderCommands().Should().BeEmpty();
        (await run.Db.SentReminders.AsNoTracking().CountAsync()).Should().Be(2 * 2 + 1);
    }

    private static async Task<Run> Seed(int habitCount)
    {
        var counter = new CountingDbCommandInterceptor();
        var factory = new SqliteOrbitDbContextFactory(counter);
        var db = factory.Context;
        var user = User.Create("Reminder user", "reminder@example.com").Value;
        db.Users.Add(user);
        var habits = Enumerable.Range(0, habitCount + 1).Select(index => Habit.Create(new HabitCreateParams(
            HabitSchedule.Recurring, user.Id, $"Habit {index}", FrequencyUnit.Day, 1, Today,
            DueTime: NineAm, ReminderEnabled: true, ReminderTimes: [15])).Value).ToArray();
        db.Habits.AddRange(habits);
        foreach (var habit in habits.Take(habitCount))
            db.SentReminders.AddRange(SentReminder.Create(habit.Id, Today, 15), SentReminder.Create(habit.Id, Today.AddDays(-1), 15));
        db.SentReminders.Add(SentReminder.Create(habits[^1].Id, Today, 15));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var repository = new GenericRepository<Habit>(db);
        var dates = Substitute.For<IUserDateService>();
        dates.GetUserTodayAsync(user.Id, Arg.Any<CancellationToken>()).Returns(Today);
        dates.GetUserWeekStartDayAsync(user.Id, Arg.Any<CancellationToken>()).Returns(1);
        var unit = new UnitOfWork(db, new DatabaseConnectionSettings());
        var configs = Substitute.For<IAppConfigService>();
        configs.GetAsync(AppConfigKeys.FreeMaxHabits, AppConstants.DefaultFreeMaxHabits, Arg.Any<CancellationToken>()).Returns(1000);
        var payGate = new PayGateService(repository, new GenericRepository<User>(db), configs, dates,
            Substitute.For<IFeatureFlagService>());
        var handler = new BulkUpdateHabitsCommandHandler(repository, dates, payGate, unit,
            new MemoryCache(new MemoryCacheOptions()), NullLogger<BulkUpdateHabitsCommandHandler>.Instance,
            Substitute.For<IGenericRepository<Tag>>(), Substitute.For<IGenericRepository<Goal>>(),
            HabitCreationServices.Over(db, unit, dates).Goals, configs, new GenericRepository<SentReminder>(db));
        counter.Reset();
        return new Run(factory, counter, handler, user.Id, habits.Take(habitCount).Select(habit => habit.Id).ToArray(), habits[^1].Id);
    }

    private sealed class Run(SqliteOrbitDbContextFactory factory, CountingDbCommandInterceptor counter,
        BulkUpdateHabitsCommandHandler handler, Guid userId, Guid[] changed, Guid untouched) : IAsyncDisposable
    {
        public BulkUpdateHabitsCommandHandler Handler { get; } = handler;
        public Guid UserId { get; } = userId;
        public Guid[] Changed { get; } = changed;
        public OrbitDbContext Db => factory.Context;

        public IReadOnlyList<(bool IsSelect, string Sql)> SentReminderCommands() => counter.Commands
            .Where(command => command.Sql.Contains("\"SentReminders\"", StringComparison.Ordinal))
            .Select(command => (command.Sql.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase), command.Sql))
            .ToList();

        public async Task AssertOnlyTodayOfChangedRemindersGone()
        {
            var rows = await Db.SentReminders.AsNoTracking().ToListAsync();
            rows.Where(row => Changed.Contains(row.HabitId)).Should().OnlyContain(row => row.Date < Today);
            rows.Count(row => Changed.Contains(row.HabitId)).Should().Be(Changed.Length);
            rows.Should().ContainSingle(row => row.HabitId == untouched && row.Date == Today);
        }

        public ValueTask DisposeAsync()
        {
            factory.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
