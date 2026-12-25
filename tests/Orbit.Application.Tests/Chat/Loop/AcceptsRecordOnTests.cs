using System.Globalization;
using FluentAssertions;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Entities;

namespace Orbit.Application.Tests.Chat.Loop;

public class AcceptsRecordOnTests
{
    private static readonly DateOnly Today = LoopAccount.Today;

    private static bool Accepts(Habit habit, string date, bool dueDateResolved = false) =>
        HabitScheduleService.AcceptsRecordOn(habit, DateOnly.Parse(date, CultureInfo.InvariantCulture), Today, 1, dueDateResolved);

    [Theory]
    [InlineData("2026-10-01")]
    [InlineData("2026-10-14")]
    [InlineData("2026-10-20")]
    public void ATask_AcceptsARecordOnAnyDay(string date)
    {
        Accepts(LoopAccount.Task("Rent", new(2026, 10, 10)), date).Should().BeTrue();
        Accepts(LoopAccount.Someday("Paint"), date).Should().BeTrue();
    }

    [Theory]
    [InlineData("2026-10-12", true)]
    [InlineData("2026-10-13", false)]
    [InlineData("2026-10-15", true)]
    [InlineData("2026-10-16", false)]
    public void AHabitOnFixedDays_AcceptsOnlyItsDays(string date, bool expected) =>
        Accepts(LoopAccount.Daily("Gym", due: new(2026, 10, 15), days: [DayOfWeek.Monday, DayOfWeek.Thursday]), date).Should().Be(expected);

    [Fact]
    public void APlannedPastDay_IsAcceptedAfterALaterRecordMovedTheDueDate() =>
        Accepts(LoopAccount.Daily("Read", due: new(2026, 10, 15)), "2026-10-08").Should().BeTrue();

    [Fact]
    public void ADayBeforeTheStart_IsNotAccepted() =>
        Accepts(LoopAccount.Daily("Read", start: new(2026, 10, 10)), "2026-10-09").Should().BeFalse();

    [Fact]
    public void ADayAfterTheEnd_IsNotAccepted()
    {
        var habit = LoopAccount.Daily("Read", due: new(2026, 10, 15), end: new(2026, 10, 16));
        Accepts(habit, "2026-10-16").Should().BeTrue();
        Accepts(habit, "2026-10-17").Should().BeFalse();
    }

    [Fact]
    public void AMissedDay_IsAcceptedTodayAndNotTomorrow()
    {
        var missed = LoopAccount.Daily("Gym", due: new(2026, 10, 12), days: [DayOfWeek.Monday]);
        Accepts(missed, "2026-10-14").Should().BeTrue();
        Accepts(missed, "2026-10-15").Should().BeFalse();
    }

    [Fact]
    public void AMissedDayThatHasARecord_DoesNotOpenToday() =>
        Accepts(LoopAccount.Daily("Gym", due: new(2026, 10, 12), days: [DayOfWeek.Monday]).DoneOn(new DateOnly(2026, 10, 12)), "2026-10-14", dueDateResolved: true)
            .Should().BeFalse();

    [Fact]
    public void AMissedDayOfABadHabit_DoesNotOpenToday() =>
        Accepts(LoopAccount.Daily("Smoke", due: new(2026, 10, 12), bad: true, days: [DayOfWeek.Monday]), "2026-10-14").Should().BeFalse();

    [Theory]
    [InlineData("2026-10-11")]
    [InlineData("2026-10-14")]
    [InlineData("2026-10-18")]
    public void AFlexibleHabit_AcceptsAnyDayAfterItsStart(string date) => Accepts(LoopAccount.Flexible("Swim", 3), date).Should().BeTrue();

    [Fact]
    public void AFlexibleHabit_DoesNotAcceptADayBeforeItsStart() => Accepts(LoopAccount.Flexible("Swim", 3), "2026-08-01").Should().BeFalse();
}
