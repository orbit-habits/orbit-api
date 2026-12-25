using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.ValueObjects;

namespace Orbit.Infrastructure.Tests.Services;

public partial class ReminderSchedulerServiceTests
{
    [Theory]
    [InlineData(DayOfWeek.Wednesday, true)]
    [InlineData(DayOfWeek.Sunday, false)]
    public async Task CheckAndSendReminders_MovedOccurrence_RemindsOnTheMovedDayAndNotOnTheOldDay(
        DayOfWeek patternDay, bool movedToToday)
    {
        await using var dbContext = CreateSqliteDbContext();
        var push = SuccessfulPush();
        var user = User.Create("Alex", "alex@test.com").Value;
        var firstDue = Enumerable.Range(0, 7).Select(offset => UtcToday.AddDays(-offset))
            .First(date => date.DayOfWeek == patternDay);
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, user.Id, "Swim", FrequencyUnit.Day, 1,
            firstDue, Days: [patternDay], ReminderEnabled: true,
            ScheduledReminders: [new ScheduledReminderTime(ScheduledReminderWhen.SameDay, new TimeOnly(0, 0))])).Value;
        habit.MoveOccurrenceTo(movedToToday ? UtcToday : UtcToday.AddDays(3)).IsSuccess.Should().BeTrue();
        dbContext.Users.Add(user);
        dbContext.Habits.Add(habit);
        await dbContext.SaveChangesAsync();

        await CreateService(dbContext, push).CheckAndSendReminders(CancellationToken.None);

        var sent = await dbContext.SentReminders.Where(reminder => reminder.HabitId == habit.Id).ToListAsync();
        if (movedToToday)
            sent.Should().ContainSingle(reminder => reminder.Date == UtcToday);
        else
            sent.Should().BeEmpty("the occurrence of today moved to another day");
        await push.Received(movedToToday ? 1 : 0).TrySendToUserAsync(
            user.Id, habit.Title, Arg.Any<string>(), "/", Arg.Any<CancellationToken>());
    }
}
