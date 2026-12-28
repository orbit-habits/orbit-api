using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Orbit.Application.Habits.Queries;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Tests.Persistence;

/// <summary>
/// The month and the day read the past days of a repeating habit from its plan. A log, a skip or a move of one day, and the
/// undo of each, change only the day that they name. https://github.com/iSoron/uhabits/discussions/689
/// </summary>
public class PastPlannedDaysReadTests
{
    private static readonly DateOnly Today = new(2026, 6, 15);
    private static readonly DateOnly Start = Today.AddDays(-40);
    private static readonly DateOnly From = Today.AddDays(-35);
    private const string LogState = "state";

    public static TheoryData<string> Repeats => new() { "daily", "every two days", "chosen weekdays", "days of the month" };

    [Theory]
    [MemberData(nameof(Repeats))]
    public async Task APastMissedDayStaysAfterALogASkipAMoveAndEachUndoOfToday(string repeat)
    {
        using var account = await Account.Create(repeat);
        var before = await account.PastPlannedDays();
        before.Should().NotBeEmpty().And.OnlyContain(date => date >= From && date < Today);

        await account.Log(Today);
        (await account.PastPlannedDays()).Should().Equal(before);
        (await account.MonthDays()).Should().Contain(Today);

        await account.Change(habit => habit.Unlog(Today).IsSuccess.Should().BeTrue());
        (await account.PastPlannedDays()).Should().Equal(before);

        var skip = await account.Skip(habit => HabitScheduleService.SkipOccurrence(habit, Today, 1));
        (await account.PastPlannedDays()).Should().Equal(before);
        (await account.MonthDays()).Should().NotContain(Today);
        await account.Undo(skip);
        (await account.PastPlannedDays()).Should().Equal(before);
        (await account.MonthDays()).Should().Contain(Today);

        var move = await account.Skip(habit => HabitScheduleService.MoveOccurrence(habit, Today, Today.AddDays(3), 1));
        (await account.PastPlannedDays()).Should().Equal(before);
        (await account.MonthDays()).Should().NotContain(Today);
        await account.Undo(move);
        (await account.PastPlannedDays()).Should().Equal(before);
    }

    [Theory]
    [MemberData(nameof(Repeats))]
    public async Task ASkippedPastDayIsNotPlannedUntilItsUndo(string repeat)
    {
        using var account = await Account.Create(repeat);
        var before = await account.PastPlannedDays();
        var skippedDay = before[^1];

        var skip = await account.Skip(habit => HabitScheduleService.SkipOccurrence(habit, skippedDay, 1));
        (await account.PastPlannedDays()).Should().Equal(before.Where(date => date != skippedDay));
        (await account.DayHasHabit(skippedDay)).Should().BeFalse();
        (await account.DayHasHabit(before[0])).Should().BeTrue();

        await account.Undo(skip);
        (await account.PastPlannedDays()).Should().Equal(before);
        (await account.DayHasHabit(skippedDay)).Should().BeTrue();
    }

    private sealed class Account(User user, Guid habitId) : IDisposable
    {
        private readonly SqliteOrbitDbContextFactory _factory = new();
        private readonly IUserDateService _dates = DatesOf(user);

        private OrbitDbContext Database => _factory.Context;

        private static IUserDateService DatesOf(User user)
        {
            var dates = Substitute.For<IUserDateService>();
            dates.GetUserTodayAsync(user.Id, Arg.Any<CancellationToken>()).Returns(Today);
            dates.GetUserWeekStartDayAsync(user.Id, Arg.Any<CancellationToken>()).Returns(1);
            dates.GetUserTimeZoneAsync(user.Id, Arg.Any<CancellationToken>()).Returns(TimeZoneInfo.Utc);
            return dates;
        }

        public static async Task<Account> Create(string repeat)
        {
            var user = User.Create("Plan", "plan@example.test").Value;
            var habit = Habit.Create(repeat switch
            {
                "daily" => Params(user.Id, FrequencyUnit.Day, 1),
                "every two days" => Params(user.Id, FrequencyUnit.Day, 2),
                "chosen weekdays" => Params(user.Id, FrequencyUnit.Day, 1) with
                {
                    Days = [DayOfWeek.Monday, DayOfWeek.Wednesday, DayOfWeek.Friday]
                },
                _ => Params(user.Id, FrequencyUnit.Month, 1) with { MonthDays = [Start.Day, Today.Day] },
            }).Value;
            var account = new Account(user, habit.Id);
            account.Database.Users.Add(user);
            account.Database.Habits.Add(habit);
            await account.Database.SaveChangesAsync();
            account.Database.ChangeTracker.Clear();
            return account;
        }

        private static HabitCreateParams Params(Guid userId, FrequencyUnit unit, int quantity) =>
            new(HabitSchedule.Recurring, userId, "Vitamin", unit, quantity, Start);

        public async Task Log(DateOnly date)
        {
            var habit = await Load();
            var log = habit.Log(date, advanceDueDate: date >= Today);
            log.IsSuccess.Should().BeTrue();
            Database.HabitLogs.Add(log.Value);
            await Database.SaveChangesAsync();
            Database.ChangeTracker.Clear();
        }

        public async Task Change(Action<Habit> change)
        {
            var habit = await Load();
            change(habit);
            await Database.SaveChangesAsync();
            Database.ChangeTracker.Clear();
        }

        public async Task<Guid> Skip(Func<Habit, Orbit.Domain.Common.Result> skip)
        {
            var habit = await Load();
            var receipt = HabitSkipUndo.Create(Guid.NewGuid(), habit).Value;
            skip(habit).IsSuccess.Should().BeTrue();
            await Database.SaveChangesAsync();
            receipt.Seal(habit, null, LogState);
            Database.HabitSkipUndos.Add(receipt);
            await Database.SaveChangesAsync();
            Database.ChangeTracker.Clear();
            return receipt.Id;
        }

        public async Task Undo(Guid skipId)
        {
            var habit = await Load();
            var receipt = await Database.HabitSkipUndos.SingleAsync(skip => skip.Id == skipId);
            receipt.Undo(habit, LogState).IsSuccess.Should().BeTrue();
            await Database.SaveChangesAsync();
            Database.ChangeTracker.Clear();
        }

        private Task<Habit> Load() => Database.Habits.Include(habit => habit.Logs).SingleAsync(habit => habit.Id == habitId);

        /// <summary>The past days of the habit in the month and in the day query. Both must agree.</summary>
        public async Task<List<DateOnly>> PastPlannedDays()
        {
            var month = (await MonthDays()).Where(date => date < Today).ToList();
            var day = await new GetHabitScheduleQueryHandler(new GenericRepository<Habit>(Database),
                    new HabitScheduleLogReader(Database), new HabitSchedulePageLoader(Database), _dates,
                    Substitute.For<IUnitOfWork>(), repeatReminderReader: Substitute.For<IRepeatReminderReader>())
                .Handle(new GetHabitScheduleQuery(user.Id, From, Today.AddDays(-1)), CancellationToken.None);
            Database.ChangeTracker.Clear();
            day.IsSuccess.Should().BeTrue();
            var dayDates = day.Value.Items.SingleOrDefault(item => item.Id == habitId)?.ScheduledDates.ToList() ?? [];
            dayDates.Should().Equal(month);
            return month;
        }

        public async Task<List<DateOnly>> MonthDays()
        {
            var result = await new GetCalendarMonthQueryHandler(new GenericRepository<Habit>(Database), _dates,
                    Substitute.For<IUnitOfWork>(), Substitute.For<IRepeatReminderReader>())
                .Handle(new GetCalendarMonthQuery(user.Id, From, Today.AddDays(5)), CancellationToken.None);
            Database.ChangeTracker.Clear();
            result.IsSuccess.Should().BeTrue();
            var item = result.Value.Habits.SingleOrDefault(habit => habit.Id == habitId);
            if (item is null)
                return [];
            var dates = item.Instances is { Count: > 0 } instances ? instances.Select(instance => instance.Date) : item.ScheduledDates;
            return dates.Where(date => date >= From).Distinct().Order().ToList();
        }

        public async Task<bool> DayHasHabit(DateOnly date)
        {
            var result = await new GetHabitScheduleQueryHandler(new GenericRepository<Habit>(Database),
                    new HabitScheduleLogReader(Database), new HabitSchedulePageLoader(Database), _dates,
                    Substitute.For<IUnitOfWork>(), repeatReminderReader: Substitute.For<IRepeatReminderReader>())
                .Handle(new GetHabitScheduleQuery(user.Id, date, date), CancellationToken.None);
            Database.ChangeTracker.Clear();
            return result.Value.Items.Any(item => item.Id == habitId);
        }

        public void Dispose() => _factory.Dispose();
    }
}
