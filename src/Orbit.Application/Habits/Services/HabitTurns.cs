using Orbit.Application.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Models;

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
    /// A turn is done when enough logs fall inside it. For a habit to avoid, it is done while the slips stay under the
    /// target. The turn that can still be done is open. A log after <paramref name="today"/> does not count, and a turn
    /// after the end date does not exist.
    /// </summary>
    public static List<HabitTurn> NewestFirst(
        Habit habit,
        IEnumerable<DateOnly> logDates,
        DateOnly today,
        DateOnly habitStart,
        int weekStartDay) =>
        Judge(habit, logDates, today, habitStart, weekStartDay, Periods(habit, today, habitStart, weekStartDay, counted: false));

    /// <summary>
    /// The turns that the streaks and the rates count. They are the turns of <see cref="NewestFirst"/>, and also the ones
    /// after the end date of a habit whose streak ends when the habit does.
    /// </summary>
    public static List<HabitTurn> CountedNewestFirst(
        Habit habit,
        IEnumerable<DateOnly> logDates,
        DateOnly today,
        DateOnly habitStart,
        int weekStartDay) =>
        Judge(habit, logDates, today, habitStart, weekStartDay, Periods(habit, today, habitStart, weekStartDay, counted: true));

    /// <summary>True when one turn is a block of days, weeks, months or years, and a log on any of its days keeps it.</summary>
    public static bool CountsByPeriod(Habit habit) => habit.Schedule == HabitSchedule.Recurring && !HasChosenDays(habit);

    /// <summary>True when that block is made of calendar weeks, months or years, and not of days.</summary>
    public static bool CountsByCalendarPeriod(Habit habit) => CountsByPeriod(habit) && habit.FrequencyUnit != FrequencyUnit.Day;

    /// <summary>
    /// The settled turns of a window, for a habit that <see cref="CountsByCalendarPeriod"/>: each turn that ends in the window,
    /// and the turn after it when a log of the window already keeps it. The day is where a chart draws the turn.
    /// </summary>
    public static IEnumerable<(DateOnly Day, bool Done)> SettledIn(
        ReadWindow window,
        Habit habit,
        IReadOnlyCollection<DateOnly> logDates,
        DateOnly today,
        DateOnly habitStart,
        int weekStartDay)
    {
        var anchor = habit.ScheduledStartDate ?? habit.NextDueDate;
        foreach (var turn in NewestFirst(habit, logDates, window.To, habitStart, weekStartDay)
            .TakeWhile(turn => turn.End >= window.From))
        {
            var from = turn.Start > window.From ? turn.Start : window.From;
            var to = turn.End < window.To ? turn.End : window.To;
            if (turn.State == HabitTurnState.Done)
            {
                var logged = logDates.Where(date => date >= from && date <= to).Select(date => (DateOnly?)date).Max();
                if (turn.End <= window.To || logged is not null)
                    yield return (logged ?? to, true);
            }
            else if (turn.State == HabitTurnState.Missed || (turn.End <= window.To && turn.End < today))
            {
                yield return (PatternDay(habit, from, to, anchor, weekStartDay) ?? to, false);
            }
        }
    }

    /// <summary>The first day of the turn that holds <paramref name="date"/>.</summary>
    public static DateOnly StartOf(Habit habit, DateOnly date, int weekStartDay) =>
        PeriodOf(habit, date, habit.ScheduledStartDate ?? habit.NextDueDate, weekStartDay).Start;

    private static List<HabitTurn> Judge(
        Habit habit,
        IEnumerable<DateOnly> logDates,
        DateOnly today,
        DateOnly habitStart,
        int weekStartDay,
        IEnumerable<(DateOnly Start, DateOnly End)> periods)
    {
        var flexible = habit.Schedule == HabitSchedule.Flexible;
        var days = logDates
            .Where(date => date <= today
                && (!flexible || HabitScheduleService.IsActiveIntervalWeek(habit, date, weekStartDay, habitStart)))
            .Select(date => date.DayNumber)
            .Order()
            .ToList();
        var target = flexible ? habit.FrequencyQuantity ?? 1 : 1;

        var anchor = habit.ScheduledStartDate ?? habit.NextDueDate;
        return periods
            .Take(AppConstants.StreakLogWindowDays)
            .Select(period => (period.Start, period.End, State: StateOf(period.Start, period.End)))
            .Where(turn => turn.State is not null)
            .Select(turn => new HabitTurn(turn.Start, turn.End, turn.State!.Value))
            .ToList();

        HabitTurnState? StateOf(DateOnly start, DateOnly end)
        {
            var from = (flexible || habit.IsBadHabit) && start < habitStart ? habitStart : start;
            var reached = CountBetween(days, from, end) >= target;
            if (habit.IsBadHabit)
                return reached ? HabitTurnState.Missed : HabitTurnState.Done;
            if (reached)
                return HabitTurnState.Done;
            if (IsSetAside(habit, start, end, anchor, weekStartDay))
                return null;
            return end >= today ? HabitTurnState.Open : HabitTurnState.Missed;
        }
    }

    /// <summary>
    /// True when a skip or a move set aside each day of the plan in the turn, so the turn is not due, as on the Calendar.
    /// A log in the turn still keeps it. https://github.com/orbit-habits/orbit-tickets/issues/3215
    /// </summary>
    private static bool IsSetAside(Habit habit, DateOnly start, DateOnly end, DateOnly anchor, int weekStartDay)
    {
        if (habit.Schedule != HabitSchedule.Recurring || habit.SetAsideDates.Count == 0)
            return false;

        var setAside = false;
        for (var date = start; date <= end; date = date.AddDays(1))
        {
            if (habit.IsSetAside(date))
                setAside = true;
            else if (HabitScheduleService.IsMovedOccurrence(habit, date) || HabitScheduleService.IsPatternDay(habit, date, anchor, weekStartDay))
                return false;
        }

        return setAside;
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
        Habit habit, DateOnly today, DateOnly habitStart, int weekStartDay, bool counted)
    {
        if (habit.Schedule is HabitSchedule.OneTime or HabitSchedule.General || habit.FrequencyQuantity is null)
        {
            if (counted || habitStart <= today)
                yield return (habitStart, habitStart);
            yield break;
        }

        var anchor = habit.ScheduledStartDate ?? habit.NextDueDate;
        var chosenDays = HasChosenDays(habit);
        var flexible = habit.Schedule == HabitSchedule.Flexible;
        var newestDay = !counted || StopsAtItsEnd(habit) ? Earlier(habit.EndDate, today) : today;
        var horizon = (counted ? today : newestDay).AddDays(1 - AppConstants.StreakLogWindowDays);
        var oldestDay = (chosenDays || flexible) && horizon > habitStart ? horizon : habitStart;
        var cursor = newestDay;
        while (cursor >= oldestDay)
        {
            var (start, end) = chosenDays ? (cursor, cursor) : PeriodOf(habit, cursor, anchor, weekStartDay);
            var held = flexible
                ? HoldsActiveWeek(habit, start < oldestDay ? oldestDay : start, Earlier(end, today), habitStart, weekStartDay)
                : IsTurn(habit, start, end, anchor, habitStart, weekStartDay);
            if (held)
                yield return (start, start > habit.EndDate || (counted && flexible) ? end : Earlier(habit.EndDate, end));
            cursor = start.AddDays(-1);
        }
    }

    private static DateOnly Earlier(DateOnly? first, DateOnly second) => first < second ? first.Value : second;

    private static bool IsTurn(Habit habit, DateOnly start, DateOnly end, DateOnly anchor, DateOnly habitStart, int weekStartDay) =>
        HasChosenDays(habit)
            ? IsChosenDay(habit, start, habitStart, weekStartDay)
            : (habit.IntervalWeeks ?? 1) == 1 || PatternDay(habit, start, end, anchor, weekStartDay) is not null;

    private static bool HasChosenDays(Habit habit) =>
        habit.Schedule == HabitSchedule.Recurring
        && (habit.MonthDays.Count > 1 || (habit.FrequencyUnit == FrequencyUnit.Day && habit.FrequencyQuantity == 1));

    private static bool StopsAtItsEnd(Habit habit) =>
        habit.Schedule == HabitSchedule.Recurring && (habit.IntervalWeeks is > 1 || habit.MonthDays.Count > 0);

    private static bool IsChosenDay(Habit habit, DateOnly date, DateOnly habitStart, int weekStartDay) =>
        StopsAtItsEnd(habit)
            ? HabitScheduleService.IsHabitDueOnDateForStreakLookback(habit, date, habitStart, weekStartDay)
            : habit.Days.Count == 0 || habit.Days.Contains(date.DayOfWeek);

    private static bool HoldsActiveWeek(Habit habit, DateOnly start, DateOnly end, DateOnly habitStart, int weekStartDay)
    {
        if ((habit.IntervalWeeks ?? 1) == 1)
            return true;

        for (var date = start; date <= end; date = date.AddDays(1))
        {
            if (HabitScheduleService.IsActiveIntervalWeek(habit, date, weekStartDay, habitStart))
                return true;
        }

        return false;
    }

    private static DateOnly? PatternDay(Habit habit, DateOnly start, DateOnly end, DateOnly anchor, int weekStartDay)
    {
        for (var date = start; date <= end; date = date.AddDays(1))
        {
            if (HabitScheduleService.IsPatternDay(habit, date, anchor, weekStartDay))
                return date;
        }

        return null;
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
