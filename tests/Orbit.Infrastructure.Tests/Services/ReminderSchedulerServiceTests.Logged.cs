using System.Data.Common;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.ValueObjects;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Tests.Persistence;

namespace Orbit.Infrastructure.Tests.Services;

public partial class ReminderSchedulerServiceTests
{
    private static readonly DateOnly WeekStart = new(2027, 9, 20);

    [Theory]
    [InlineData(ScheduledReminderWhen.SameDay, 0)]
    [InlineData(ScheduledReminderWhen.DayBefore, 1)]
    public async Task Scheduled_FlexibleHabitLoggedForTheDay_SendsNoReminder(ScheduledReminderWhen when, int logOffset)
    {
        await using var dbContext = CreateSqliteDbContext();
        var push = SuccessfulPush();
        var today = WeekStart.AddDays(1);
        var habit = await SeedFlexibleAsync(dbContext, dueTime: null, when, today.AddDays(logOffset));

        await CreateService(dbContext, push, ClockAt(today, 20, 0)).CheckAndSendReminders(CancellationToken.None);

        (await dbContext.SentReminders.CountAsync(row => row.HabitId == habit.Id)).Should().Be(0);
    }

    [Fact]
    public async Task Scheduled_MovedOccurrenceLoggedOnItsMovedDay_SendsNoReminder()
    {
        await using var dbContext = CreateSqliteDbContext();
        var push = SuccessfulPush();
        var user = User.Create("Alex", "alex@test.com").Value;
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, user.Id, "Swim", FrequencyUnit.Day, 1,
            WeekStart, Days: [DayOfWeek.Monday], ReminderEnabled: true,
            ScheduledReminders: [new ScheduledReminderTime(ScheduledReminderWhen.SameDay, new TimeOnly(20, 0))])).Value;
        var movedDay = WeekStart.AddDays(2);
        habit.MoveOccurrenceTo(movedDay).IsSuccess.Should().BeTrue();
        habit.Log(movedDay, advanceDueDate: false).IsSuccess.Should().BeTrue();
        dbContext.AddRange(user, habit);
        await dbContext.SaveChangesAsync();

        await CreateService(dbContext, push, ClockAt(movedDay, 20, 0)).CheckAndSendReminders(CancellationToken.None);

        (await dbContext.SentReminders.CountAsync(row => row.HabitId == habit.Id)).Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FlexibleTargetMet_SendsNoReminderUntilTheNextWindow(bool withDueTime)
    {
        await using var dbContext = CreateSqliteDbContext();
        var push = SuccessfulPush();
        var clock = ClockAt(WeekStart.AddDays(3), 20, 0);
        var habit = await SeedFlexibleAsync(dbContext, withDueTime ? new TimeOnly(20, 0) : null, ScheduledReminderWhen.SameDay,
            WeekStart, WeekStart.AddDays(1), WeekStart.AddDays(2));
        var service = CreateService(dbContext, push, clock);

        for (var day = 3; day < 7; day++)
        {
            clock.SetUtcNow(ClockAt(WeekStart.AddDays(day), 20, 0).GetUtcNow());
            await service.CheckAndSendReminders(CancellationToken.None);
        }
        (await dbContext.SentReminders.CountAsync(row => row.HabitId == habit.Id)).Should().Be(0);

        clock.SetUtcNow(ClockAt(WeekStart.AddDays(7), 20, 0).GetUtcNow());
        await service.CheckAndSendReminders(CancellationToken.None);
        (await dbContext.SentReminders.SingleAsync(row => row.HabitId == habit.Id)).Date.Should().Be(WeekStart.AddDays(7));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FlexibleTargetOpen_StillSendsTheReminder(bool withDueTime)
    {
        await using var dbContext = CreateSqliteDbContext();
        var push = SuccessfulPush();
        var habit = await SeedFlexibleAsync(dbContext, withDueTime ? new TimeOnly(20, 0) : null, ScheduledReminderWhen.SameDay,
            WeekStart, WeekStart.AddDays(1));

        await CreateService(dbContext, push, ClockAt(WeekStart.AddDays(3), 20, 0)).CheckAndSendReminders(CancellationToken.None);

        (await dbContext.SentReminders.CountAsync(row => row.HabitId == habit.Id)).Should().Be(1);
    }

    [Theory]
    [InlineData(false, 1, 1)]
    [InlineData(true, 1, 1)]
    [InlineData(false, 3, 0)]
    [InlineData(true, 3, 0)]
    public async Task SeveralTimesADay_RemindsUntilTheLastOneIsDone(bool withDueTime, int done, int reminders)
    {
        await using var dbContext = CreateSqliteDbContext();
        var push = SuccessfulPush();
        var user = User.Create("Alex", "alex@test.com").Value;
        var time = new TimeOnly(20, 0);
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Flexible, user.Id, "Water", FrequencyUnit.Day, 3,
            DueDate: WeekStart, DueTime: withDueTime ? time : null, ReminderEnabled: true,
            ReminderTimes: withDueTime ? [0] : null,
            ScheduledReminders: withDueTime ? null : [new ScheduledReminderTime(ScheduledReminderWhen.SameDay, time)])).Value;
        for (var log = 0; log < done; log++)
            habit.Log(WeekStart, advanceDueDate: false).IsSuccess.Should().BeTrue();
        dbContext.AddRange(user, habit);
        await dbContext.SaveChangesAsync();

        await CreateService(dbContext, push, ClockAt(WeekStart, 20, 0)).CheckAndSendReminders(CancellationToken.None);

        (await dbContext.SentReminders.CountAsync(row => row.HabitId == habit.Id)).Should().Be(reminders);
    }

    [Fact]
    public async Task Tick_OneAccountFailsToLoad_OthersStillGetTheirReminders()
    {
        var failure = new FailOneAccountInterceptor();
        using var factory = new SqliteOrbitDbContextFactory(failure);
        var push = SuccessfulPush();
        var users = SeedDueRelativeReminders(factory.Context, 3);
        await factory.Context.SaveChangesAsync();
        failure.UserId = users[1].Id;

        await CreateService(factory.Context, push).CheckAndSendReminders(CancellationToken.None);

        await push.Received(1).TrySendToUserAsync(users[0].Id, Arg.Any<string>(), Arg.Any<string>(), "/", Arg.Any<CancellationToken>());
        await push.Received(1).TrySendToUserAsync(users[2].Id, Arg.Any<string>(), Arg.Any<string>(), "/", Arg.Any<CancellationToken>());
        await push.DidNotReceive().TrySendToUserAsync(users[1].Id, Arg.Any<string>(), Arg.Any<string>(), "/", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Scheduled_TimeInsideTheSkippedHour_ComesWhenTheClockJumps()
    {
        await using var dbContext = CreateSqliteDbContext();
        var push = SuccessfulPush();
        var day = new DateOnly(2027, 3, 14);
        var user = User.Create("Alex", "alex@test.com").Value;
        user.SetTimeZone("America/New_York").IsSuccess.Should().BeTrue();
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, user.Id, "Water", FrequencyUnit.Day, 1,
            DueDate: day, ReminderEnabled: true,
            ScheduledReminders: [new ScheduledReminderTime(ScheduledReminderWhen.SameDay, new TimeOnly(2, 30))])).Value;
        dbContext.AddRange(user, habit);
        await dbContext.SaveChangesAsync();
        var clock = new MutableTimeProvider(new DateTimeOffset(2027, 3, 14, 6, 59, 0, TimeSpan.Zero));
        var service = CreateService(dbContext, push, clock);

        await service.CheckAndSendReminders(CancellationToken.None);
        (await dbContext.SentReminders.CountAsync()).Should().Be(0);
        clock.SetUtcNow(new DateTimeOffset(2027, 3, 14, 7, 0, 0, TimeSpan.Zero));
        await service.CheckAndSendReminders(CancellationToken.None);
        clock.SetUtcNow(new DateTimeOffset(2027, 3, 14, 7, 1, 0, TimeSpan.Zero));
        await service.CheckAndSendReminders(CancellationToken.None);

        (await dbContext.SentReminders.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Tick_ReminderPush_ExpiresAfterOneHour()
    {
        await using var dbContext = CreateSqliteDbContext();
        var push = SuccessfulPush();
        SeedDueRelativeReminders(dbContext, 1);
        await dbContext.SaveChangesAsync();

        await CreateService(dbContext, push).CheckAndSendReminders(CancellationToken.None);

        await push.Received(1).TrySendManyAsync(
            Arg.Is<IReadOnlyList<Orbit.Domain.Models.PushDelivery>>(sent => sent.Single().TimeToLive == TimeSpan.FromHours(1)),
            Arg.Any<Func<int, Task>>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(90, "en", "Due in 1 hour 30 minutes")]
    [InlineData(90, "pt-BR", "Em 1 hora e 30 minutos")]
    [InlineData(2000, "en", "Due in 1 day 9 hours 20 minutes")]
    [InlineData(2000, "pt-BR", "Em 1 dia, 9 horas e 20 minutos")]
    [InlineData(1441, "en", "Due in 1 day 1 minute")]
    [InlineData(1500, "pt-BR", "Em 1 dia e 1 hora")]
    public void FormatReminderText_MixedDuration_NamesEveryPart(int minutesBefore, string language, string expected)
    {
        FormatReminderText(minutesBefore, language).Should().Be(expected);
    }

    private static MutableTimeProvider ClockAt(DateOnly date, int hour, int minute) =>
        new(new DateTimeOffset(date.ToDateTime(new TimeOnly(hour, minute)), TimeSpan.Zero));

    private static async Task<Habit> SeedFlexibleAsync(OrbitDbContext dbContext, TimeOnly? dueTime,
        ScheduledReminderWhen when, params DateOnly[] logged)
    {
        var user = User.Create("Alex", "alex@test.com").Value;
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Flexible, user.Id, "Run", FrequencyUnit.Week, 3,
            DueDate: WeekStart, DueTime: dueTime, ReminderEnabled: true,
            ReminderTimes: dueTime is null ? null : [0],
            ScheduledReminders: dueTime is null ? [new ScheduledReminderTime(when, new TimeOnly(20, 0))] : null)).Value;
        foreach (var date in logged)
            habit.Log(date, advanceDueDate: false).IsSuccess.Should().BeTrue();
        dbContext.AddRange(user, habit);
        await dbContext.SaveChangesAsync();
        return habit;
    }

    private sealed class FailOneAccountInterceptor : DbCommandInterceptor
    {
        internal Guid? UserId { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (UserId is { } id && command.CommandText.Contains("FROM \"Habits\"", StringComparison.Ordinal)
                && command.Parameters.Cast<DbParameter>().Any(parameter =>
                    Guid.TryParse(parameter.Value?.ToString(), out var value) && value == id))
                throw new InvalidOperationException("one account cannot load");
            return new(result);
        }
    }
}
