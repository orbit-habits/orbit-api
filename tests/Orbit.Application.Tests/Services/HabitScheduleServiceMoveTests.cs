using FluentAssertions;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;

namespace Orbit.Application.Tests.Services;

/// <summary>
/// The guard of a move: the habit is due on the moved day, and a move never changes a pattern day.
/// https://www.todoist.com/help/todoist/features/introduction-to-recurring-dates-YUYVJJAV
/// </summary>
public class HabitScheduleServiceMoveTests
{
    private static readonly DateOnly Wednesday = new(2026, 12, 16);
    private static readonly DateOnly Monday = new(2026, 12, 21);

    public static TheoryData<string, DateOnly> Patterns => new()
    {
        { "every-wednesday", Monday },
        { "every-day", Monday },
        { "every-monday", Monday },
        { "every-3-days", new DateOnly(2026, 12, 20) },
        { "monthly-31", Monday },
        { "monthly-chosen-days", Monday },
        { "every-2-weeks", Monday },
        { "yearly-feb-29", new DateOnly(2028, 3, 6) },
    };

    private static Habit Create(string pattern) => pattern switch
    {
        "every-wednesday" => Recurring(FrequencyUnit.Day, 1, Wednesday, days: [DayOfWeek.Wednesday]),
        "every-day" => Recurring(FrequencyUnit.Day, 1, Wednesday),
        "every-monday" => Recurring(FrequencyUnit.Day, 1, Monday, days: [DayOfWeek.Monday]),
        "every-3-days" => Recurring(FrequencyUnit.Day, 3, Wednesday),
        "monthly-31" => Recurring(FrequencyUnit.Month, 1, new DateOnly(2026, 12, 31)),
        "monthly-chosen-days" => Recurring(FrequencyUnit.Month, 1, Wednesday, monthDays: [5, 16]),
        "every-2-weeks" => Recurring(FrequencyUnit.Week, 2, Wednesday),
        "yearly-feb-29" => Recurring(FrequencyUnit.Year, 1, new DateOnly(2028, 2, 29)),
        _ => throw new ArgumentOutOfRangeException(nameof(pattern)),
    };

    private static Habit Recurring(FrequencyUnit unit, int quantity, DateOnly due,
        IReadOnlyList<DayOfWeek>? days = null, IReadOnlyList<int>? monthDays = null) =>
        Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, Guid.NewGuid(), "Habit", unit, quantity, due,
            Days: days, MonthDays: monthDays)).Value;

    private static List<DateOnly> PatternDays(Habit habit, DateOnly after, int days) =>
        Enumerable.Range(1, days).Select(after.AddDays)
            .Where(date => HabitScheduleService.IsHabitDueOnDate(habit, date)).ToList();

    [Theory]
    [MemberData(nameof(Patterns))]
    public void Move_KeepsEachPatternDayOfTheNext60DaysAndIsDueOnTheMovedDay(string pattern, DateOnly toDate)
    {
        var original = Create(pattern);
        var moved = Create(pattern);
        var expected = PatternDays(original, toDate, 60);

        moved.MoveOccurrenceTo(toDate).IsSuccess.Should().BeTrue();

        PatternDays(moved, toDate, 60).Should().Equal(expected, $"{pattern} keeps its pattern after the move");
        HabitScheduleService.IsHabitDueOnDate(moved, toDate).Should().BeTrue();
        Enumerable.Range(1, Math.Max(0, toDate.DayNumber - original.NextDueDate.DayNumber - 1))
            .Select(original.NextDueDate.AddDays)
            .Where(date => HabitScheduleService.IsHabitDueOnDate(moved, date))
            .Should().BeEmpty("nothing is due between the old due day and the moved day");
    }

    [Theory]
    [MemberData(nameof(Patterns))]
    public void LogAndUnlogOnTheMovedDay_KeepEachPatternDay(string pattern, DateOnly toDate)
    {
        var habit = Create(pattern);
        habit.MoveOccurrenceTo(toDate);
        var expected = PatternDays(habit, toDate, 60);

        habit.Log(toDate).IsSuccess.Should().BeTrue();
        PatternDays(habit, toDate, 60).Should().Equal(expected);
        habit.Unlog(toDate).IsSuccess.Should().BeTrue();
        PatternDays(habit, toDate, 60).Should().Equal(expected);
        HabitScheduleService.IsHabitDueOnDate(habit, toDate).Should().BeTrue();
    }

    [Fact]
    public void WeeklyWednesdayMovedToMonday_ShowsMondayUntilALogThenWednesday()
    {
        var habit = Create("every-wednesday");
        habit.MoveOccurrenceTo(Monday);

        HabitScheduleService.DisplayDueDate(habit).Should().Be(Monday);
        HabitScheduleService.GetScheduledDates(habit, Wednesday.AddDays(1), Monday.AddDays(9))
            .Should().Equal(Monday, new DateOnly(2026, 12, 23), new DateOnly(2026, 12, 30));

        habit.Log(Monday);

        HabitScheduleService.DisplayDueDate(habit).Should().Be(new DateOnly(2026, 12, 23));
        HabitScheduleService.IsHabitDueOnDate(habit, new DateOnly(2026, 12, 23)).Should().BeTrue();
    }

    [Fact]
    public void MissedMovedDay_IsOverdueOnTuesdayUntilASkipClearsIt()
    {
        var habit = Create("every-wednesday");
        habit.MoveOccurrenceTo(Monday);
        var tuesday = Monday.AddDays(1);

        HabitScheduleService.IsOverdueOnDate(habit, tuesday).Should().BeTrue();
        HabitScheduleService.GetInstances(habit, tuesday, tuesday, tuesday)
            .Should().ContainSingle(instance => instance.Date == Monday && instance.Status == InstanceStatus.Overdue);

        habit.AdvanceDueDate(tuesday);

        HabitScheduleService.IsOverdueOnDate(habit, tuesday).Should().BeFalse();
        HabitScheduleService.DisplayDueDate(habit).Should().Be(new DateOnly(2026, 12, 23));
    }

    [Fact]
    public void FlexibleMovedToMonday_IsHiddenUntilMondayAndKeepsItsThreeTimes()
    {
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Flexible, Guid.NewGuid(), "Gym",
            FrequencyUnit.Week, 3, Wednesday)).Value;

        habit.MoveOccurrenceTo(Monday);

        HabitScheduleService.IsHabitDueOnDate(habit, Monday.AddDays(-1)).Should().BeFalse();
        HabitScheduleService.IsHabitDueOnDate(habit, Monday).Should().BeTrue();
        HabitScheduleService.GetRemainingCompletions(habit, Monday, habit.Logs, 1).Should().Be(3);
    }
}
