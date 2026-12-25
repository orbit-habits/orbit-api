using FluentAssertions;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;

namespace Orbit.Domain.Tests.Entities;

/// <summary>
/// A move sends the next occurrence of a habit to one chosen day and keeps its pattern.
/// Today is Wednesday 2026-12-16 and the chosen day is Monday 2026-12-21.
/// </summary>
public class HabitMoveOccurrenceTests
{
    private static readonly DateOnly Wednesday = new(2026, 12, 16);
    private static readonly DateOnly Monday = new(2026, 12, 21);
    private static readonly DateOnly NextWednesday = new(2026, 12, 23);

    private static Habit EveryWednesday(DateOnly? endDate = null) => Habit.Create(new HabitCreateParams(
        HabitSchedule.Recurring, Guid.NewGuid(), "Swim", FrequencyUnit.Day, 1, Wednesday,
        Days: [DayOfWeek.Wednesday], EndDate: endDate)).Value;

    [Fact]
    public void WeeklyWednesdayMovedToMonday_IsDueMondayOnceThenNextWednesday()
    {
        var habit = EveryWednesday();
        var anchor = habit.ScheduledStartDate;
        var dayOfMonth = habit.OriginalDayOfMonth;

        habit.MoveOccurrenceTo(Monday).IsSuccess.Should().BeTrue();

        habit.MovedOccurrenceDate.Should().Be(Monday);
        habit.NextDueDate.Should().Be(NextWednesday);
        habit.ScheduledStartDate.Should().Be(anchor ?? Wednesday);
        habit.OriginalDayOfMonth.Should().Be(dayOfMonth);
        habit.Days.Should().Equal(DayOfWeek.Wednesday);
    }

    [Fact]
    public void LogAndUnlogOnTheMovedDay_KeepTheNextWednesday()
    {
        var habit = EveryWednesday();
        habit.MoveOccurrenceTo(Monday);

        habit.Log(Monday).IsSuccess.Should().BeTrue();
        habit.NextDueDate.Should().Be(NextWednesday);
        habit.MovedOccurrenceDate.Should().Be(Monday);

        habit.Unlog(Monday).IsSuccess.Should().BeTrue();
        habit.NextDueDate.Should().Be(NextWednesday);
        habit.MovedOccurrenceDate.Should().Be(Monday);
    }

    [Fact]
    public void SkipOfAMissedMovedDayOnTuesday_ClearsItAndKeepsWednesday()
    {
        var habit = EveryWednesday();
        habit.MoveOccurrenceTo(Monday);

        habit.AdvanceDueDate(Monday.AddDays(1)).IsSuccess.Should().BeTrue();

        habit.MovedOccurrenceDate.Should().BeNull();
        habit.NextDueDate.Should().Be(NextWednesday);
    }

    [Fact]
    public void MoveOfAMovedHabit_KeepsOnlyTheLastDay()
    {
        var habit = EveryWednesday();
        habit.MoveOccurrenceTo(Monday);

        habit.MoveOccurrenceTo(new DateOnly(2026, 12, 25)).IsSuccess.Should().BeTrue();

        habit.MovedOccurrenceDate.Should().Be(new DateOnly(2026, 12, 25));
        habit.NextDueDate.Should().Be(new DateOnly(2026, 12, 30));
    }

    [Fact]
    public void MoveToAPatternDay_HoldsNoMovedDay()
    {
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, Guid.NewGuid(), "Plan week",
            FrequencyUnit.Day, 1, Wednesday.AddDays(5), Days: [DayOfWeek.Monday])).Value;

        habit.MoveOccurrenceTo(Monday).IsSuccess.Should().BeTrue();

        habit.NextDueDate.Should().Be(Monday);
        habit.MovedOccurrenceDate.Should().BeNull();
    }

    [Fact]
    public void EveryDayMovedToMonday_IsNextDueMonday()
    {
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, Guid.NewGuid(), "Walk",
            FrequencyUnit.Day, 1, Wednesday)).Value;

        habit.MoveOccurrenceTo(Monday).IsSuccess.Should().BeTrue();

        habit.NextDueDate.Should().Be(Monday);
        habit.MovedOccurrenceDate.Should().BeNull();
    }

    [Theory]
    [InlineData(HabitSchedule.OneTime)]
    [InlineData(HabitSchedule.Flexible)]
    public void OneTimeAndFlexible_BecomeDueOnTheChosenDay(HabitSchedule schedule)
    {
        var habit = Habit.Create(new HabitCreateParams(schedule, Guid.NewGuid(), "Errand",
            schedule == HabitSchedule.Flexible ? FrequencyUnit.Week : null,
            schedule == HabitSchedule.Flexible ? 3 : null, Wednesday.AddDays(-2))).Value;

        habit.MoveOccurrenceTo(Monday).IsSuccess.Should().BeTrue();

        habit.NextDueDate.Should().Be(Monday);
        habit.MovedOccurrenceDate.Should().BeNull();
        habit.Logs.Should().BeEmpty();
    }

    [Fact]
    public void EndDateBeforeTheChosenDay_FailsAndChangesNothing()
    {
        var habit = EveryWednesday(endDate: new DateOnly(2026, 12, 20));

        var result = habit.MoveOccurrenceTo(Monday);

        result.ErrorCode.Should().Be(DomainErrors.MoveAfterEndDate.Code);
        habit.NextDueDate.Should().Be(Wednesday);
        habit.MovedOccurrenceDate.Should().BeNull();
    }

    [Fact]
    public void GeneralHabit_FailsWithTheGeneralCode()
    {
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.General, Guid.NewGuid(), "Read",
            null, null, Wednesday)).Value;

        habit.MoveOccurrenceTo(Monday).ErrorCode.Should().Be(DomainErrors.CannotSkipGeneralHabit.Code);
        habit.NextDueDate.Should().Be(Wednesday);
    }

    [Fact]
    public void UndoOfAMove_RestoresTheStateBeforeIt()
    {
        var habit = EveryWednesday();
        habit.MoveOccurrenceTo(new DateOnly(2026, 12, 18));
        var before = (habit.NextDueDate, habit.ScheduledStartDate, habit.MovedOccurrenceDate, habit.IsCompleted);
        var receipt = HabitSkipUndo.Create(Guid.NewGuid(), habit).Value;

        habit.MoveOccurrenceTo(Monday);
        receipt.Seal(habit, null, "logs");
        receipt.Undo(habit, "logs").IsSuccess.Should().BeTrue();

        (habit.NextDueDate, habit.ScheduledStartDate, habit.MovedOccurrenceDate, habit.IsCompleted).Should().Be(before);
    }

    [Fact]
    public void EditThatSendsTheShownMovedDayBack_KeepsThePattern()
    {
        var habit = EveryWednesday();
        habit.MoveOccurrenceTo(Monday);

        habit.Update(new HabitUpdateParams(HabitSchedule.Recurring, "Swim laps", null, FrequencyUnit.Day, 1,
            [DayOfWeek.Wednesday], false, Monday, UserToday: Wednesday)).IsSuccess.Should().BeTrue();

        habit.MovedOccurrenceDate.Should().Be(Monday);
        habit.NextDueDate.Should().Be(NextWednesday);
    }
}
