using Orbit.Application.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;

namespace Orbit.Application.Habits.Services;

public enum HabitTurnState { Done, Missed, Open }

public readonly record struct HabitTurn(DateOnly Start, DateOnly End, HabitTurnState State);

/// <summary>
/// The turns of a habit: one turn is one period of its repeat. A daily habit has one turn for each day, and a habit with
/// chosen days has one for each chosen day. Any other habit has one for each block of days, calendar weeks, months or years.
/// The apps draw the same turns with <c>packages/shared/src/utils/habit-turns.ts</c>, and both test suites hold the same cases.
/// </summary>
public static class HabitTurns
{
    private const int DaysInWeek = 7;
    private const int MonthsInYear = 12;
    private const int TurnsOfTheHabitPage = 30;

    /// <summary>
    /// The turns from the one of <paramref name="today"/> back to the one that holds <paramref name="habitStart"/>.
    /// A turn is done when enough logs fall inside it, or when no slip does for a habit to avoid. The turn that can
    /// still be done is open. A turn after the end date does not exist.
    /// </summary>
    public static List<HabitTurn> NewestFirst(
        Habit habit,
        IEnumerable<DateOnly> logDates,
        DateOnly today,
        DateOnly habitStart,
        int weekStartDay)
    {
        var days = logDates
            .Where(date => habit.Schedule != HabitSchedule.Flexible
                || HabitScheduleService.IsActiveIntervalWeek(habit, date, weekStartDay))
            .Select(date => date.DayNumber)
            .Order()
            .ToList();
        var target = habit.Schedule == HabitSchedule.Flexible ? habit.FrequencyQuantity ?? 1 : 1;

        return Periods(habit, today, habitStart, weekStartDay)
            .Take(AppConstants.StreakLogWindowDays)
            .Select(period => new HabitTurn(period.Start, period.End, StateOf(period.Start, period.End)))
            .ToList();

        HabitTurnState StateOf(DateOnly start, DateOnly end)
        {
            if (habit.IsBadHabit)
                return CountBetween(days, start > habitStart ? start : habitStart, end) == 0
                    ? HabitTurnState.Done
                    : HabitTurnState.Missed;
            if (CountBetween(days, start, end) >= target)
                return HabitTurnState.Done;
            return end >= today ? HabitTurnState.Open : HabitTurnState.Missed;
        }
    }

    /// <summary>
    /// The first day of the logs that the page of a habit needs: one year back, or the start of its last 30 turns when
    /// they reach further. The extra week covers each first day of the week of the account.
    /// </summary>
    public static DateOnly LogsFrom(Habit habit, DateOnly today)
    {
        var yearBack = today.AddDays(-AppConstants.HabitLogsLookbackDays);
        var oldestTurn = NewestFirst(habit, [], today, habit.ScheduledStartDate ?? habit.NextDueDate, weekStartDay: 1)
            .Take(TurnsOfTheHabitPage)
            .Select(turn => (DateOnly?)turn.Start.AddDays(-DaysInWeek))
            .LastOrDefault();
        return oldestTurn < yearBack ? oldestTurn.Value : yearBack;
    }

    private static IEnumerable<(DateOnly Start, DateOnly End)> Periods(
        Habit habit, DateOnly today, DateOnly habitStart, int weekStartDay)
    {
        if (habitStart > today)
            yield break;

        if (habit.Schedule is HabitSchedule.OneTime or HabitSchedule.General || habit.FrequencyQuantity is null)
        {
            yield return (habitStart, habitStart);
            yield break;
        }

        var anchor = habit.ScheduledStartDate ?? habit.NextDueDate;
        var chosenDays = HasChosenDays(habit);
        var cursor = habit.EndDate is { } lastDay && lastDay < today ? lastDay : today;
        var oldestChosenDay = cursor.DayNumber - AppConstants.StreakLogWindowDays;
        while (cursor >= habitStart && (!chosenDays || cursor.DayNumber > oldestChosenDay))
        {
            var (start, end) = chosenDays ? (cursor, cursor) : PeriodOf(habit, cursor, anchor, weekStartDay);
            if (HoldsOccurrence(habit, start < habitStart && habit.Schedule == HabitSchedule.Flexible ? habitStart : start, end, anchor, weekStartDay))
                yield return (start, habit.EndDate is { } endDate && endDate < end ? endDate : end);
            cursor = start.AddDays(-1);
        }
    }

    private static bool HasChosenDays(Habit habit) =>
        habit.Schedule == HabitSchedule.Recurring
        && (habit.MonthDays.Count > 1 || (habit.FrequencyUnit == FrequencyUnit.Day && habit.FrequencyQuantity == 1));

    private static bool HoldsOccurrence(Habit habit, DateOnly start, DateOnly end, DateOnly anchor, int weekStartDay)
    {
        if (!HasChosenDays(habit) && (habit.IntervalWeeks ?? 1) == 1)
            return true;

        for (var date = start; date <= end; date = date.AddDays(1))
        {
            if (habit.Schedule == HabitSchedule.Flexible
                ? HabitScheduleService.IsActiveIntervalWeek(habit, date, weekStartDay)
                : HabitScheduleService.IsPatternDay(habit, date, anchor, weekStartDay))
                return true;
        }

        return false;
    }

    private static (DateOnly Start, DateOnly End) PeriodOf(Habit habit, DateOnly date, DateOnly anchor, int weekStartDay)
    {
        if (habit.Schedule == HabitSchedule.Flexible)
            return habit.CompletionPeriod(date, weekStartDay);

        var quantity = habit.FrequencyQuantity ?? 1;
        switch (habit.FrequencyUnit)
        {
            case FrequencyUnit.Week:
                var weeks = LeastCommonMultiple(quantity, habit.IntervalWeeks ?? 1);
                return DayBlock(date, WeekMath.WeekStart(anchor, weekStartDay), DaysInWeek * weeks);
            case FrequencyUnit.Month:
                var month = BlockStart(MonthNumber(date), MonthNumber(anchor), quantity);
                return MonthBlock(month, quantity);
            case FrequencyUnit.Year:
                var year = BlockStart(date.Year, anchor.Year, quantity);
                return MonthBlock(year * MonthsInYear, quantity * MonthsInYear);
            default:
                return DayBlock(date, anchor, quantity);
        }
    }

    private static (DateOnly Start, DateOnly End) DayBlock(DateOnly date, DateOnly anchor, int size)
    {
        var start = DateOnly.FromDayNumber(Math.Max(0, BlockStart(date.DayNumber, anchor.DayNumber, size)));
        return (start, start.AddDays(size - 1));
    }

    private static (DateOnly Start, DateOnly End) MonthBlock(int firstMonth, int months)
    {
        var start = new DateOnly(firstMonth / MonthsInYear, firstMonth % MonthsInYear + 1, 1);
        return (start, start.AddMonths(months).AddDays(-1));
    }

    private static int MonthNumber(DateOnly date) => date.Year * MonthsInYear + date.Month - 1;

    private static int BlockStart(int value, int anchor, int size) =>
        value - ((value - anchor) % size + size) % size;

    private static int LeastCommonMultiple(int first, int second)
    {
        var (a, b) = (first, second);
        while (b != 0)
            (a, b) = (b, a % b);
        return first / a * second;
    }

    private static int CountBetween(List<int> days, DateOnly start, DateOnly end) =>
        FirstIndexFrom(days, end.DayNumber + 1) - FirstIndexFrom(days, start.DayNumber);

    private static int FirstIndexFrom(List<int> days, int day)
    {
        var (low, high) = (0, days.Count);
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (days[middle] < day)
                low = middle + 1;
            else
                high = middle;
        }
        return low;
    }
}
