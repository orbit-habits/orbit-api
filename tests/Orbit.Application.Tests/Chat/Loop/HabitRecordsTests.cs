using FluentAssertions;
using Orbit.Application.Chat.Loop;
using Orbit.Domain.Entities;

namespace Orbit.Application.Tests.Chat.Loop;

public class HabitRecordsTests
{
    private static readonly DateOnly Monday = new(2026, 10, 5);
    private static readonly DateOnly Sunday = new(2026, 10, 11);

    private static HabitDay[] Week(Habit habit) => [.. HabitRecords.Read([habit], Monday, Sunday, TimeZoneInfo.Utc, 1)];

    [Fact]
    public void ADailyHabit_HasOnePlannedDayForEachDay()
    {
        var days = Week(LoopAccount.Daily("Read").DoneOn(Monday, Monday.AddDays(2)));

        days.Select(day => day.Date).Should().Equal(Enumerable.Range(0, 7).Select(Monday.AddDays));
        days.Should().OnlyContain(day => day.Planned);
        days.Where(day => day.Done).Select(day => day.Date).Should().Equal(Monday, Monday.AddDays(2));
        HabitRecords.Count(days).Should().Be("2 of 7 (29%)");
    }

    [Fact]
    public void ARecordOnADayWithNoPlan_IsDoneAndDoesNotRaiseTheCount()
    {
        var days = Week(LoopAccount.Daily("Gym", days: [DayOfWeek.Monday, DayOfWeek.Thursday]).DoneOn(Monday, Monday.AddDays(1)));

        days.Select(day => (day.Date, day.Planned, day.Done)).Should().Equal(
            (Monday, true, true), (Monday.AddDays(1), false, true), (Monday.AddDays(3), true, false));
        HabitRecords.Count(days).Should().Be("1 of 2 (50%)");
    }

    [Fact]
    public void ABadHabit_HasNoPlanAndEachRecordIsASlip()
    {
        var days = Week(LoopAccount.Daily("Smoke", bad: true).DoneOn(Monday, Sunday));

        days.Select(day => (day.Date, day.Planned, day.Done)).Should().Equal((Monday, false, true), (Sunday, false, true));
        HabitRecords.Count(days).Should().Be("2");
    }

    [Fact]
    public void AFlexibleHabit_HasNoPlannedDay()
    {
        var days = Week(LoopAccount.Flexible("Swim", 3).DoneOn(Monday, Monday.AddDays(4)));

        days.Should().HaveCount(2).And.OnlyContain(day => !day.Planned && day.Done);
    }

    [Theory]
    [InlineData(4, "2026-09-14", "2026-10-11", 16)]
    [InlineData(3, "2026-10-05", "2026-10-11", 3)]
    [InlineData(3, "2026-10-05", "2026-10-05", 0)]
    [InlineData(4, "2026-10-08", "2026-10-11", 2)]
    public void AFlexibleHabit_AsksForItsTimesInThePeriod(int times, string from, string to, int asked) =>
        HabitRecords.Plan(LoopAccount.Flexible("Swim", times), [], DateOnly.Parse(from, System.Globalization.CultureInfo.InvariantCulture),
            DateOnly.Parse(to, System.Globalization.CultureInfo.InvariantCulture), TimeZoneInfo.Utc, 1).Asked.Should().Be(asked);

    [Fact]
    public void AHabitWithPlannedDays_HasNoFlexiblePlan() => HabitRecords.Plan(LoopAccount.Daily("Read"), [], Monday, Sunday, TimeZoneInfo.Utc, 1).Asked.Should().Be(0);

    [Theory]
    [InlineData("0 4", "2 of 6 (33%)")]
    [InlineData("0 1 2 3 4", "5 done, but 3 of the 6 planned were missed in the weaker weeks (50% kept)")]
    [InlineData("0 1 2 7 8 9", "6 of 6 (100%)")]
    [InlineData("", "0 of 6 (0%)")]
    public void AFlexibleHabit_CountsWeekByWeek(string doneOn, string expected)
    {
        var habit = LoopAccount.Flexible("Run", 3);
        HabitDay[] days = [.. doneOn.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(day =>
            new HabitDay(habit, Monday.AddDays(int.Parse(day, System.Globalization.CultureInfo.InvariantCulture)), Planned: false, Done: true))];

        HabitRecords.Count(days, HabitRecords.Plan(habit, days, Monday, Monday.AddDays(13), TimeZoneInfo.Utc, 1)).Should().Be(expected);
    }

    [Fact]
    public void ATaskWithNoDate_HasNoPlannedDay() => Week(LoopAccount.Someday("Paint")).Should().BeEmpty();

    [Fact]
    public void ADeletedRecord_DoesNotCount()
    {
        var habit = LoopAccount.Daily("Read").DoneOn(Monday);
        habit.Unlog(Monday).IsSuccess.Should().BeTrue();

        Week(habit).Should().NotContain(day => day.Done);
    }

    [Fact]
    public void TheDaysBeforeTheHabitWasMade_AreNotPlanned()
    {
        var habit = LoopAccount.Daily("New", start: new(2026, 10, 9), created: new(2026, 10, 9, 8, 0, 0, DateTimeKind.Utc));

        Week(habit).Select(day => day.Date).Should().Equal(new DateOnly(2026, 10, 9), new DateOnly(2026, 10, 10), Sunday);
    }

    [Fact]
    public void ARecordOutsideThePeriod_IsLeftOut() =>
        Week(LoopAccount.Daily("Smoke", bad: true).DoneOn(Monday.AddDays(-1), Sunday.AddDays(1))).Should().BeEmpty();

    [Theory]
    [InlineData("2026-10-14", 1, "2026-10-12")]
    [InlineData("2026-10-12", 1, "2026-10-12")]
    [InlineData("2026-10-11", 1, "2026-10-05")]
    [InlineData("2026-10-14", 0, "2026-10-11")]
    [InlineData("2026-10-11", 0, "2026-10-11")]
    [InlineData("2026-10-10", 0, "2026-10-04")]
    [InlineData("2027-01-01", 1, "2026-12-28")]
    public void WeekStart_FollowsTheSettingOfThePerson(string date, int firstDay, string expected) =>
        HabitRecords.WeekStart(DateOnly.Parse(date, System.Globalization.CultureInfo.InvariantCulture), firstDay).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture).Should().Be(expected);

    [Fact]
    public void Count_OfNothing_IsZero() => HabitRecords.Count([]).Should().Be("0");
}
