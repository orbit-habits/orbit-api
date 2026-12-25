using FluentAssertions;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Loop;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;

namespace Orbit.Application.Tests.Chat;

public class AccountPictureTests
{
    private static readonly DateOnly Monday = new(2026, 12, 21);
    private static readonly Guid Person = Guid.NewGuid();

    private static Habit Daily(string title, int? hour = null, DayOfWeek[]? days = null) => Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, Person, title,
        FrequencyUnit.Day, 1, Monday, Days: days, DueTime: hour is { } at ? new TimeOnly(at, 0) : null)).Value;

    private static Habit Task(string title, DateOnly date, int? hour = null) => Habit.Create(new HabitCreateParams(HabitSchedule.OneTime, Person, title,
        null, null, date, DueTime: hour is { } at ? new TimeOnly(at, 0) : null)).Value;

    private static string[] NextDays(params Habit[] habits) => [.. AccountPicture.Read(new(null, habits, [], [],
        new HabitTodaySnapshot(new HashSet<Guid>(), new HashSet<Guid>(), new HashSet<Guid>()), Monday, new DateTime(2026, 12, 21, 8, 0, 0), TimeZoneInfo.Utc, "en"), new ShortIds())
        .Single(section => section.Title == "## The next 21 days").Blocks];

    [Fact]
    public void TheNextDays_NameAnItemOfEveryDayOnce()
    {
        var lines = NextDays(Daily("Lunch", 12), Daily("Breakfast", 8), Daily("Stand-up", 9, [DayOfWeek.Monday]), Daily("Water"),
            Task("Dentist", Monday.AddDays(1), 10), Task("Rent", Monday.AddDays(1)));

        lines[0].Should().Be("each of these days has: 08:00 Breakfast, 12:00 Lunch");
        lines[1].Should().Be("Mon 12-21, Mon 12-28, Mon 01-04 repeat: 09:00 Stand-up");
        lines[2].Should().Be("Tue 12-22 tasks with a time: 10:00 Dentist");
        lines[3].Should().Be("Tue 12-22 tasks with no time: 1: Rent");
        lines[^3].Should().Be("number of items on each day from Mon 12-21, the habits with no time included: Mon 4, Tue 5, Wed 3, Thu 3, Fri 3, Sat 3, Sun 3");
        lines[^2].Should().Be("number of items on each day from Mon 12-28, the habits with no time included: Mon 4, Tue 3, Wed 3, Thu 3, Fri 3, Sat 3, Sun 3");
        lines[^1].Should().Be("number of items on each day from Mon 01-04, the habits with no time included: Mon 4, Tue 3, Wed 3, Thu 3, Fri 3, Sat 3, Sun 3");
        lines.Should().HaveCount(7);
    }

    [Fact]
    public void ANewItemOfEveryDay_ChangesFourLines()
    {
        Habit breakfast = Daily("Breakfast", 8), dentist = Task("Dentist", Monday.AddDays(1), 10);

        NextDays(breakfast, dentist, Daily("Read", 22)).Except(NextDays(breakfast, dentist)).Should().HaveCount(4);
    }

    [Fact]
    public void ADayWithNoTime_HasNoLineOfItsOwn()
    {
        var lines = NextDays(Task("Dentist", Monday, 10));

        lines.Should().HaveCount(4);
        lines[0].Should().Be("Mon 12-21 tasks with a time: 10:00 Dentist");
        lines[1].Should().StartWith("number of items on each day");
    }
}
