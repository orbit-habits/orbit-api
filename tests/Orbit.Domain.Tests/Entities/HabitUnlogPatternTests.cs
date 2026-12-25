using FluentAssertions;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;

namespace Orbit.Domain.Tests.Entities;

public class HabitUnlogPatternTests
{
    [Theory]
    [InlineData(FrequencyUnit.Week, 1, null, "2026-12-21", "2026-12-24", "2026-12-21")]
    [InlineData(FrequencyUnit.Week, 2, null, "2026-12-21", "2026-12-24", "2026-12-21")]
    [InlineData(FrequencyUnit.Week, 1, 2, "2026-12-14", "2026-12-24", "2026-12-14")]
    [InlineData(FrequencyUnit.Day, 5, null, "2026-12-21", "2026-12-24", "2026-12-21")]
    [InlineData(FrequencyUnit.Month, 1, null, "2026-12-21", "2026-12-24", "2026-12-21")]
    [InlineData(FrequencyUnit.Month, 1, null, "2027-01-31", "2027-02-02", "2027-01-31")]
    [InlineData(FrequencyUnit.Year, 1, null, "2026-12-21", "2026-12-24", "2026-12-21")]
    [InlineData(FrequencyUnit.Year, 1, null, "2028-02-29", "2028-03-02", "2028-02-29")]
    public void Unlog_OverdueCompletion_GivesTheMissedDayBack(
        FrequencyUnit unit, int quantity, int? intervalWeeks, string missed, string logged, string expected)
    {
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, Guid.NewGuid(), "Water the plants",
            unit, quantity, DateOnly.Parse(missed), IntervalWeeks: intervalWeeks)).Value;
        var today = DateOnly.Parse(logged);
        habit.Log(today).IsSuccess.Should().BeTrue();
        habit.NextDueDate.Should().BeAfter(today);

        habit.Unlog(today).IsSuccess.Should().BeTrue();

        habit.NextDueDate.Should().Be(DateOnly.Parse(expected));
    }

    [Fact]
    public void Unlog_OverdueWeekdayHabit_GivesTheMissedWeekdayBack()
    {
        var monday = new DateOnly(2026, 12, 21);
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, Guid.NewGuid(), "Train",
            FrequencyUnit.Day, 1, monday, Days: [DayOfWeek.Monday])).Value;
        habit.Log(monday.AddDays(3)).IsSuccess.Should().BeTrue();

        habit.Unlog(monday.AddDays(3)).IsSuccess.Should().BeTrue();

        habit.NextDueDate.Should().Be(monday);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Unlog_FirstDayOutsideTheWeekdays_GivesTheFirstDayBack(int daysLate)
    {
        var thursday = new DateOnly(2026, 12, 24);
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, Guid.NewGuid(), "Train",
            FrequencyUnit.Day, 1, thursday, Days: [DayOfWeek.Wednesday])).Value;
        habit.Log(thursday.AddDays(daysLate)).IsSuccess.Should().BeTrue();

        habit.Unlog(thursday.AddDays(daysLate)).IsSuccess.Should().BeTrue();

        habit.NextDueDate.Should().Be(thursday);
    }

    [Fact]
    public void Unlog_OverdueMonthDaysHabit_GivesTheMissedDayBack()
    {
        var missed = new DateOnly(2026, 12, 15);
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, Guid.NewGuid(), "Pay the rent",
            FrequencyUnit.Month, 1, missed, MonthDays: [1, 15])).Value;
        habit.Log(missed.AddDays(3)).IsSuccess.Should().BeTrue();

        habit.Unlog(missed.AddDays(3)).IsSuccess.Should().BeTrue();

        habit.NextDueDate.Should().Be(missed);
    }

    [Fact]
    public void Unlog_CompletionOfALaterDay_KeepsAnEarlierMissedDay()
    {
        var missed = new DateOnly(2026, 12, 20);
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, Guid.NewGuid(), "Read",
            FrequencyUnit.Day, 1, missed)).Value;
        habit.Log(missed.AddDays(2), advanceDueDate: false).IsSuccess.Should().BeTrue();

        habit.Unlog(missed.AddDays(2)).IsSuccess.Should().BeTrue();

        habit.NextDueDate.Should().Be(missed);
    }
}
