using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.ValueObjects;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Tests.Services;

public partial class ReminderSchedulerServiceTests
{
    private const string SaoPaulo = "America/Sao_Paulo";

    private async Task<(Guid UserId, Guid HabitId)> SeedDailyHabitAsync(
        OrbitDbContext dbContext, Func<Guid, HabitCreateParams> build)
    {
        var user = User.Create("Alex", "alex@test.com").Value;
        user.SetTimeZone(SaoPaulo).IsSuccess.Should().BeTrue();
        var habit = Habit.Create(build(user.Id)).Value;
        dbContext.Users.Add(user);
        dbContext.Habits.Add(habit);
        await dbContext.SaveChangesAsync();
        return (user.Id, habit.Id);
    }

    [Fact]
    public async Task CheckAndSendReminders_RelativeReminderHoursPastToday_WaitsForTomorrow()
    {
        await using var dbContext = CreateSqliteDbContext();
        var pushService = SuccessfulPush();
        var today = new DateOnly(2027, 9, 26);
        var clock = new MutableTimeProvider(new DateTimeOffset(2027, 9, 26, 22, 45, 0, TimeSpan.Zero));
        var (_, habitId) = await SeedDailyHabitAsync(dbContext, userId => new HabitCreateParams(
            HabitSchedule.Recurring, userId, "Water", FrequencyUnit.Day, 1,
            DueDate: today, DueTime: new TimeOnly(7, 30), ReminderEnabled: true, ReminderTimes: [15]));

        var service = CreateService(dbContext, pushService, clock);
        await service.CheckAndSendReminders(CancellationToken.None);
        (await dbContext.SentReminders.CountAsync(r => r.HabitId == habitId)).Should().Be(0);

        clock.SetUtcNow(new DateTimeOffset(2027, 9, 27, 10, 15, 0, TimeSpan.Zero));
        await service.CheckAndSendReminders(CancellationToken.None);

        var sent = await dbContext.SentReminders.Where(r => r.HabitId == habitId).ToListAsync();
        sent.Should().ContainSingle().Which.Date.Should().Be(today.AddDays(1));
        await pushService.Received(1).TrySendToUserAsync(
            Arg.Any<Guid>(), "Water", Arg.Any<string>(), "/", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CheckAndSendReminders_RelativeReminderJustMissed_StillSends()
    {
        await using var dbContext = CreateSqliteDbContext();
        var pushService = SuccessfulPush();
        var clock = new MutableTimeProvider(new DateTimeOffset(2027, 9, 26, 10, 17, 0, TimeSpan.Zero));
        var (_, habitId) = await SeedDailyHabitAsync(dbContext, userId => new HabitCreateParams(
            HabitSchedule.Recurring, userId, "Water", FrequencyUnit.Day, 1,
            DueDate: new DateOnly(2027, 9, 26), DueTime: new TimeOnly(7, 30), ReminderEnabled: true, ReminderTimes: [15]));

        var service = CreateService(dbContext, pushService, clock);
        await service.CheckAndSendReminders(CancellationToken.None);

        (await dbContext.SentReminders.CountAsync(r => r.HabitId == habitId)).Should().Be(1);
    }

    [Fact]
    public async Task CheckAndSendReminders_ClockReminderHoursPastToday_DoesNotSendLate()
    {
        await using var dbContext = CreateSqliteDbContext();
        var pushService = SuccessfulPush();
        var clock = new MutableTimeProvider(new DateTimeOffset(2027, 9, 26, 22, 45, 0, TimeSpan.Zero));
        var (_, habitId) = await SeedDailyHabitAsync(dbContext, userId => new HabitCreateParams(
            HabitSchedule.Recurring, userId, "Water", FrequencyUnit.Day, 1,
            DueDate: new DateOnly(2027, 9, 26), DueTime: new TimeOnly(9, 0), ReminderEnabled: true,
            RelativeReminders: [new RelativeReminderTime(When: ScheduledReminderWhen.SameDay, Time: new TimeOnly(8, 45))]));

        var service = CreateService(dbContext, pushService, clock);
        await service.CheckAndSendReminders(CancellationToken.None);

        (await dbContext.SentReminders.CountAsync(r => r.HabitId == habitId)).Should().Be(0);
    }

    [Fact]
    public async Task CheckAndSendReminders_ScheduledReminderHoursPastToday_DoesNotSendLate()
    {
        await using var dbContext = CreateSqliteDbContext();
        var pushService = SuccessfulPush();
        var clock = new MutableTimeProvider(new DateTimeOffset(2027, 9, 26, 22, 45, 0, TimeSpan.Zero));
        var (_, habitId) = await SeedDailyHabitAsync(dbContext, userId => new HabitCreateParams(
            HabitSchedule.Recurring, userId, "Water", FrequencyUnit.Day, 1,
            DueDate: new DateOnly(2027, 9, 26), ReminderEnabled: true,
            ScheduledReminders: [new ScheduledReminderTime(ScheduledReminderWhen.SameDay, new TimeOnly(7, 30))]));

        var service = CreateService(dbContext, pushService, clock);
        await service.CheckAndSendReminders(CancellationToken.None);

        (await dbContext.SentReminders.CountAsync(r => r.HabitId == habitId)).Should().Be(0);
    }
}
