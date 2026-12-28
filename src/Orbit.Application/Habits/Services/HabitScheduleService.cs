using System.Linq.Expressions;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Habits.Services;

public record HabitInstanceItem(
    DateOnly Date,
    InstanceStatus Status,
    Guid? LogId);

public static class HabitScheduleService
{
    public static DateOnly InitialDueDate(DateOnly today, DateOnly? dueDate, DateOnly? startDate,
        IReadOnlyList<DayOfWeek>? days)
    {
        var initial = startDate ?? dueDate ?? today;
        return startDate.HasValue || days is not { Count: > 0 } ? initial
            : Enumerable.Range(0, 7).Select(initial.AddDays).FirstOrDefault(date => days.Contains(date.DayOfWeek), initial);
    }

    /// <summary>
    /// A new habit with a start date in the past moves to its next due date on or after today: a flexible habit moves to
    /// today, any other habit advances along its recurrence. The single create and the bulk create share this one method.
    /// </summary>
    public static Result CatchUpToToday(Habit habit, DateOnly today, int weekStartDay)
    {
        if (habit.Schedule != HabitSchedule.Flexible)
            return habit.CatchUpDueDate(today, weekStartDay);
        if (habit.NextDueDate < today)
            habit.PostponeTo(today);
        return Result.Success();
    }

    /// <summary>
    /// Determines if a habit is scheduled on a given date based on its
    /// frequency, quantity, active days, and anchor (due) date.
    /// For flexible habits, they appear on every date in range (filtering by log count is done separately).
    /// </summary>
    public static bool IsHabitDueOnDate(Habit habit, DateOnly target, int weekStartDay = 1)
    {
        if (habit.EndDate.HasValue && target > habit.EndDate.Value)
            return false;

        if (habit.Schedule == HabitSchedule.Flexible)
        {
            if (habit.FrequencyUnit is null) return false;
            return target >= habit.NextDueDate
                && IsActiveIntervalWeek(habit, target, weekStartDay);
        }

        var anchor = habit.NextDueDate;
        var unit = habit.FrequencyUnit;
        var qty = habit.FrequencyQuantity ?? 1;

        if (habit.Schedule is HabitSchedule.OneTime or HabitSchedule.General)
        {
            return target == habit.NextDueDate;
        }

        if (IsMovedOccurrence(habit, target)) return true;
        if (target < anchor || habit.IsSetAside(target)) return false;

        return MatchesFrequency(habit, target, anchor, unit, qty, weekStartDay);
    }

    /// <summary>
    /// Returns all dates within [from, to] where the habit is scheduled.
    /// </summary>
    public static List<DateOnly> GetScheduledDates(
        Habit habit,
        DateOnly from,
        DateOnly to,
        int weekStartDay = 1,
        DateOnly? recurrenceAnchor = null)
    {
        if (to.DayNumber - from.DayNumber > AppConstants.MaxReadRangeDays)
            to = from.AddDays(AppConstants.MaxReadRangeDays);

        var dates = new List<DateOnly>();
        var current = from;
        while (current <= to)
        {
            if (recurrenceAnchor.HasValue
                ? current >= recurrenceAnchor.Value
                    && (!habit.EndDate.HasValue || current <= habit.EndDate.Value)
                    && IsHistoricallyPlannedOnDate(habit, current, recurrenceAnchor.Value, weekStartDay)
                : IsHabitDueOnDate(habit, current, weekStartDay))
                dates.Add(current);
            current = current.AddDays(1);
        }
        return dates;
    }

    /// <summary>
    /// True when the repeat of the habit planned it on <paramref name="target"/>. A recurring habit keeps each day of its repeat
    /// from its start, also before <see cref="Habit.NextDueDate"/>, so a log, a skip or a move of one day does not hide another
    /// day, and a person can still log a missed day late. A day that a skip or a move set aside is not planned. What is due or
    /// late keeps reading <see cref="IsHabitDueOnDate"/>. https://github.com/iSoron/uhabits/discussions/689
    /// </summary>
    public static bool IsHabitPlannedOnDate(Habit habit, DateOnly target, int weekStartDay = 1) =>
        IsHabitDueOnDate(habit, target, weekStartDay) || IsPlannedBeforeDueDate(habit, target, weekStartDay);

    /// <summary>All dates within [from, to] that <see cref="IsHabitPlannedOnDate"/> holds.</summary>
    public static List<DateOnly> GetPlannedDates(Habit habit, DateOnly from, DateOnly to, int weekStartDay = 1)
    {
        if (to.DayNumber - from.DayNumber > AppConstants.MaxReadRangeDays)
            to = from.AddDays(AppConstants.MaxReadRangeDays);

        var dates = new List<DateOnly>();
        for (var current = from; current <= to; current = current.AddDays(1))
        {
            if (IsHabitPlannedOnDate(habit, current, weekStartDay))
                dates.Add(current);
        }
        return dates;
    }

    /// <summary>
    /// A day before the due date of a recurring habit to do, read from the start of its repeat. A legacy habit with no stored
    /// start has never moved its due date, so it has no such day.
    /// </summary>
    private static bool IsPlannedBeforeDueDate(Habit habit, DateOnly target, int weekStartDay) =>
        habit.Schedule == HabitSchedule.Recurring
        && !habit.IsBadHabit
        && habit.ScheduledStartDate.HasValue
        && target < habit.NextDueDate
        && !habit.IsSetAside(target)
        && WasScheduledOnDate(habit, target, weekStartDay);

    /// <summary>
    /// The day of the plan that a skip of <paramref name="targetDate"/> passes: that day when the habit is due on it, else the
    /// late turn that the skip clears, the last open due day before it. Call it before the due date moves.
    /// </summary>
    public static IReadOnlyList<DateOnly> DaysSkippedBy(Habit habit, DateOnly targetDate, int weekStartDay)
    {
        if (habit.Schedule != HabitSchedule.Recurring)
            return [];
        if (IsHabitDueOnDate(habit, targetDate, weekStartDay))
            return [targetDate];
        for (var date = targetDate.AddDays(-1); date >= OpenFrom(habit) && date >= targetDate.AddDays(-AppConstants.MaxReadRangeDays); date = date.AddDays(-1))
        {
            if (IsHabitDueOnDate(habit, date, weekStartDay) && !IsOccurrenceResolved(habit, date, null))
                return [date];
        }
        return [];
    }

    /// <summary>
    /// The days of the plan that a move from <paramref name="today"/> to <paramref name="toDate"/> passes: each due day from
    /// today to the day before <paramref name="toDate"/> with no log, and the late turn that the move takes when today is not
    /// due. Call it before the due date moves.
    /// </summary>
    public static IReadOnlyList<DateOnly> DaysPassedByMove(Habit habit, DateOnly today, DateOnly toDate, int weekStartDay)
    {
        if (habit.Schedule != HabitSchedule.Recurring)
            return [];
        var passed = new List<DateOnly>();
        if (!IsHabitDueOnDate(habit, today, weekStartDay))
            passed.AddRange(DaysSkippedBy(habit, today, weekStartDay));
        for (var date = today; date < toDate; date = date.AddDays(1))
        {
            if (IsHabitDueOnDate(habit, date, weekStartDay) && !IsOccurrenceResolved(habit, date, null))
                passed.Add(date);
        }
        return passed;
    }

    /// <summary>Skips the due day <paramref name="targetDate"/> of a recurring habit and keeps the day that it passes as set aside.</summary>
    public static Result SkipOccurrence(Habit habit, DateOnly targetDate, int weekStartDay)
    {
        var skipped = DaysSkippedBy(habit, targetDate, weekStartDay);
        var advancement = habit.AdvanceDueDate(targetDate, weekStartDay);
        if (advancement.IsSuccess)
            habit.SetAside(skipped);
        return advancement;
    }

    /// <summary>Moves the next occurrence to <paramref name="toDate"/> and keeps the days that the move passes as set aside.</summary>
    public static Result MoveOccurrence(Habit habit, DateOnly today, DateOnly toDate, int weekStartDay)
    {
        var passed = DaysPassedByMove(habit, today, toDate, weekStartDay);
        var moved = habit.MoveOccurrenceTo(toDate, weekStartDay);
        if (moved.IsSuccess)
            habit.SetAside(passed.Where(date => !IsHabitDueOnDate(habit, date, weekStartDay)));
        return moved;
    }

    /// <summary>
    /// Moves the turn of the open day <paramref name="fromDate"/> to <paramref name="toDate"/>. A move from today, of a habit with no
    /// pattern, or with no open turn before a later day keeps <see cref="MoveOccurrence"/>. A move from a later day sets aside that turn
    /// and each open turn before <paramref name="toDate"/>, and keeps each turn before that day, today included. A move from an earlier
    /// day sets aside only its missed turn. https://github.com/orbit-habits/orbit-tickets/issues/3206
    /// </summary>
    public static Result MoveOccurrenceFrom(Habit habit, DateOnly fromDate, DateOnly today, DateOnly toDate, int weekStartDay)
    {
        if (fromDate == today || habit.Schedule != HabitSchedule.Recurring || (fromDate > today && OpenFrom(habit) >= fromDate))
            return MoveOccurrence(habit, today, toDate, weekStartDay);
        if (!IsHabitPlannedOnDate(habit, fromDate, weekStartDay) || IsOccurrenceResolved(habit, fromDate, null))
            return Result.Failure(ErrorMessages.NotScheduledOnDate);

        var passed = new List<DateOnly>();
        var last = fromDate.AddDays(AppConstants.MaxReadRangeDays);
        for (var date = fromDate.AddDays(1); fromDate > today && date < toDate && date <= last; date = date.AddDays(1))
        {
            if (IsHabitDueOnDate(habit, date, weekStartDay) && !IsOccurrenceResolved(habit, date, null))
                passed.Add(date);
        }
        var moved = habit.MoveTurnTo(fromDate, passed, toDate, weekStartDay);
        if (moved.IsSuccess && !IsHabitDueOnDate(habit, toDate, weekStartDay))
            habit.HoldMovedOccurrence(toDate);
        return moved;
    }

    public static HashSet<DateOnly> GetUnionScheduledDates(
        IEnumerable<Habit> habits, DateOnly from, DateOnly to, int weekStartDay = 1)
    {
        var union = new HashSet<DateOnly>();
        foreach (var habit in habits)
        {
            if (!IsStreakContributingHabit(habit)) continue;

            foreach (var date in GetScheduledDates(habit, from, to, weekStartDay))
                union.Add(date);
        }
        return union;
    }

    /// <summary>
    /// Like <see cref="GetUnionScheduledDates"/> but uses each habit's CreatedAtUtc as
    /// the earliest possible date instead of the current DueDate. This is necessary for
    /// historical streak calculation because DueDate advances forward on each completion,
    /// making past dates invisible to the normal schedule check.
    /// </summary>
    public static HashSet<DateOnly> GetUnionScheduledDatesForStreak(
        IEnumerable<Habit> habits,
        DateOnly from,
        DateOnly to,
        TimeZoneInfo userTimeZone,
        int weekStartDay = 1)
    {
        var union = new HashSet<DateOnly>();
        foreach (var habit in habits)
        {
            if (!IsStreakContributingHabit(habit)) continue;

            var habitStart = DateOnly.FromDateTime(
                TimeZoneInfo.ConvertTimeFromUtc(habit.CreatedAtUtc, userTimeZone));
            var effectiveFrom = from < habitStart ? habitStart : from;

            var sliceFrom = effectiveFrom;
            while (sliceFrom <= to)
            {
                var sliceTo = sliceFrom.AddDays(Math.Min(AppConstants.MaxReadRangeDays, to.DayNumber - sliceFrom.DayNumber));
                foreach (var date in GetStreakScheduledDates(habit, sliceFrom, sliceTo, habitStart, weekStartDay))
                    union.Add(date);
                if (sliceTo == to)
                    break;
                sliceFrom = sliceTo.AddDays(1);
            }
        }
        return union;
    }

    private static bool IsStreakContributingHabit(Habit habit)
    {
        if (habit.IsDeleted) return false;
        if (habit.IsBadHabit) return false;
        if (habit.Schedule is HabitSchedule.General or HabitSchedule.Flexible) return false;
        if (habit.Schedule == HabitSchedule.OneTime && habit.IsCompleted) return false;
        return true;
    }

    public static (int Streak, DateOnly? LastActiveDate) ComputeStreakAsOf(
        HashSet<DateOnly> expectedDates,
        HashSet<DateOnly> completionDates,
        HashSet<DateOnly> freezeDates,
        DateOnly from,
        DateOnly anchor)
    {
        var run = new StreakRun();
        for (var date = from; date <= anchor; date = date.AddDays(1))
            run.Advance(date, expectedDates, completionDates, freezeDates, isAnchor: date == anchor);
        return (run.Streak, run.LastActiveDate);
    }

    public static List<(DateOnly Date, int Streak)> BuildStreakSeries(
        HashSet<DateOnly> expectedDates,
        HashSet<DateOnly> completionDates,
        HashSet<DateOnly> freezeDates,
        DateOnly seedFrom,
        DateOnly from,
        DateOnly to)
    {
        var points = new List<(DateOnly Date, int Streak)>();
        var run = new StreakRun();
        for (var date = seedFrom; date <= to; date = date.AddDays(1))
        {
            var streak = run.Advance(date, expectedDates, completionDates, freezeDates, isAnchor: date == to);
            if (date >= from)
                points.Add((date, streak));
        }
        return points;
    }

    private sealed class StreakRun
    {
        public int Streak { get; private set; }
        public DateOnly? LastActiveDate { get; private set; }

        public int Advance(
            DateOnly date,
            HashSet<DateOnly> expectedDates,
            HashSet<DateOnly> completionDates,
            HashSet<DateOnly> freezeDates,
            bool isAnchor)
        {
            if (!expectedDates.Contains(date))
                return Streak;

            if (completionDates.Contains(date))
            {
                Streak++;
                LastActiveDate = date;
                return Streak;
            }

            if (freezeDates.Contains(date))
            {
                LastActiveDate = date;
                return Streak;
            }

            var carried = Streak;
            if (!isAnchor)
            {
                Streak = 0;
                LastActiveDate = null;
            }
            return carried;
        }
    }

    public static List<DateOnly> GetHistoricalScheduledDates(
        Habit habit,
        DateOnly from,
        DateOnly to,
        TimeZoneInfo userTimeZone,
        int weekStartDay = 1)
    {
        var createdDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(
            DateTime.SpecifyKind(habit.CreatedAtUtc, DateTimeKind.Utc),
            userTimeZone));
        var recurrenceAnchor = habit.ScheduledStartDate ?? habit.NextDueDate;
        var scheduledStart = habit.ScheduledStartDate ?? createdDate;
        var effectiveFrom = Max(from, createdDate, scheduledStart);
        var effectiveTo = habit.EndDate.HasValue && habit.EndDate.Value < to
            ? habit.EndDate.Value
            : to;

        if (habit.DeletedAtUtc.HasValue)
        {
            var deletedDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(
                DateTime.SpecifyKind(habit.DeletedAtUtc.Value, DateTimeKind.Utc),
                userTimeZone));
            if (deletedDate < effectiveTo)
                effectiveTo = deletedDate;
        }

        if (effectiveTo < effectiveFrom)
            return [];
        if (effectiveTo.DayNumber - effectiveFrom.DayNumber > AppConstants.MaxReadRangeDays)
            effectiveTo = effectiveFrom.AddDays(AppConstants.MaxReadRangeDays);

        var dates = new List<DateOnly>();
        for (var current = effectiveFrom; current <= effectiveTo; current = current.AddDays(1))
        {
            if (IsHistoricallyPlannedOnDate(habit, current, recurrenceAnchor, weekStartDay))
                dates.Add(current);
        }
        return dates;
    }

    /// <summary>
    /// The habit can get a record on <paramref name="target"/>: it is planned on that day, it was planned on that past day
    /// even when a later record moved its due date, or a missed day makes it due today.
    /// </summary>
    public static bool AcceptsRecordOn(Habit habit, DateOnly target, DateOnly today, int weekStartDay, bool dueDateResolved) =>
        habit.Schedule is not (HabitSchedule.Recurring or HabitSchedule.Flexible)
        || IsHabitDueOnDate(habit, target, weekStartDay)
        || (target < today && WasScheduledOnDate(habit, target, weekStartDay))
        || (habit.Schedule != HabitSchedule.Flexible && target == today && HasMissedPastOccurrence(habit, today, weekStartDay, dueDateResolved));

    public static bool WasScheduledOnDate(Habit habit, DateOnly target, int weekStartDay)
    {
        var start = habit.ScheduledStartDate ?? habit.NextDueDate;
        return target >= start
            && (!habit.EndDate.HasValue || target <= habit.EndDate.Value)
            && IsHistoricallyDueOnDate(habit, target, start, weekStartDay);
    }

    /// <summary>
    /// A day that the repeat planned and that no skip or move set aside, so a count of the past reads a skipped day as not due,
    /// as the Calendar does. A record on such a day is still accepted. https://github.com/orbit-habits/orbit-tickets/issues/3215
    /// </summary>
    private static bool IsHistoricallyPlannedOnDate(Habit habit, DateOnly target, DateOnly recurrenceAnchor, int weekStartDay) =>
        IsHistoricallyDueOnDate(habit, target, recurrenceAnchor, weekStartDay)
        && (habit.Schedule != HabitSchedule.Recurring || IsMovedOccurrence(habit, target) || !habit.IsSetAside(target));

    private static bool IsHistoricallyDueOnDate(
        Habit habit,
        DateOnly target,
        DateOnly recurrenceAnchor,
        int weekStartDay)
    {
        if (habit.Schedule == HabitSchedule.Flexible)
            return habit.FrequencyUnit is not null
                && IsActiveIntervalWeek(habit, target, weekStartDay, recurrenceAnchor);

        var unit = habit.FrequencyUnit;
        if (habit.Schedule is HabitSchedule.OneTime or HabitSchedule.General)
            return target == habit.NextDueDate;
        if (IsMovedOccurrence(habit, target))
            return true;

        return MatchesFrequency(
            habit,
            target,
            recurrenceAnchor,
            unit,
            habit.FrequencyQuantity ?? 1,
            weekStartDay,
            recurrenceAnchor);
    }

    /// <summary>True on a day of the repeat pattern that starts at <paramref name="anchor"/>. A moved occurrence is not a pattern day.</summary>
    public static bool IsPatternDay(Habit habit, DateOnly target, DateOnly anchor, int weekStartDay) =>
        MatchesFrequency(habit, target, anchor, habit.FrequencyUnit, habit.FrequencyQuantity ?? 1, weekStartDay, anchor);

    /// <summary>
    /// Applies the habit's current cadence using its moving due date as the alignment anchor while
    /// allowing the live streak lookback to inspect dates back to account activity.
    /// </summary>
    public static bool IsHabitDueOnDateForStreakLookback(
        Habit habit,
        DateOnly target,
        DateOnly habitCreationDate,
        int weekStartDay = 1)
    {
        if (habit.EndDate.HasValue && target > habit.EndDate.Value)
            return false;

        if (habit.Schedule == HabitSchedule.Flexible)
        {
            if (habit.FrequencyUnit is null) return false;
            return target >= habitCreationDate
                && IsActiveIntervalWeek(habit, target, weekStartDay);
        }

        var unit = habit.FrequencyUnit;
        if (habit.Schedule is HabitSchedule.OneTime or HabitSchedule.General)
            return target == habit.NextDueDate;
        if (IsMovedOccurrence(habit, target)) return true;

        if (target < habitCreationDate) return false;

        return MatchesFrequency(habit, target, habit.NextDueDate, unit, habit.FrequencyQuantity ?? 1, weekStartDay);
    }

    private static List<DateOnly> GetStreakScheduledDates(
        Habit habit,
        DateOnly from,
        DateOnly to,
        DateOnly habitCreationDate,
        int weekStartDay)
    {
        if (to.DayNumber - from.DayNumber > AppConstants.MaxReadRangeDays)
            to = from.AddDays(AppConstants.MaxReadRangeDays);

        var dates = new List<DateOnly>();
        for (var current = from; current <= to; current = current.AddDays(1))
        {
            if (IsHabitDueOnDateForStreakLookback(habit, current, habitCreationDate, weekStartDay))
                dates.Add(current);
        }
        return dates;
    }

    private static DateOnly Max(DateOnly first, DateOnly second, DateOnly third) =>
        first > second
            ? first > third ? first : third
            : second > third ? second : third;

    public static bool HasMissedPastOccurrence(
        Habit habit,
        DateOnly today,
        int weekStartDay,
        bool dueDateResolved = false,
        IReadOnlySet<DateOnly>? resolvedDates = null)
    {
        if (habit.Schedule != HabitSchedule.Recurring || habit.IsBadHabit)
            return false;
        if (habit.MovedOccurrenceDate is { } moved
            && moved < today
            && moved >= today.AddDays(-AppConstants.DefaultOverdueWindowDays)
            && (!habit.EndDate.HasValue || moved <= habit.EndDate.Value)
            && !IsOccurrenceResolved(habit, moved, resolvedDates))
            return true;
        if (habit.NextDueDate >= today)
            return false;
        if ((!habit.EndDate.HasValue || habit.NextDueDate <= habit.EndDate.Value)
            && IsHabitDueOnDate(habit, habit.NextDueDate, weekStartDay)
            && !dueDateResolved
            && !IsOccurrenceResolved(habit, habit.NextDueDate, resolvedDates))
            return true;

        var latestOccurrence = today.AddDays(-1);
        if (habit.EndDate.HasValue && habit.EndDate.Value < latestOccurrence)
            latestOccurrence = habit.EndDate.Value;

        var earliestOccurrence = habit.NextDueDate;
        var boundedStart = latestOccurrence.AddDays(-Math.Min(
            AppConstants.MaxReadRangeDays - 1,
            latestOccurrence.DayNumber));
        if (earliestOccurrence < boundedStart)
            earliestOccurrence = boundedStart;

        for (var date = earliestOccurrence; date <= latestOccurrence; date = date.AddDays(1))
        {
            if (IsHabitDueOnDate(habit, date, weekStartDay)
                && !IsOccurrenceResolved(habit, date, resolvedDates))
                return true;
        }

        return false;
    }

    private static bool IsOccurrenceResolved(Habit habit, DateOnly date, IReadOnlySet<DateOnly>? resolvedDates) =>
        resolvedDates?.Contains(date) ?? habit.Logs.Any(log =>
            !log.IsDeleted
            && log.Date == date
            && (log.Value == 0 || log.Value > 0));

    /// <summary>
    /// True on the one day outside the pattern to which a move sent the next occurrence of a recurring habit.
    /// The habit is due on that day also when its pattern does not match it.
    /// </summary>
    public static bool IsMovedOccurrence(Habit habit, DateOnly target) =>
        habit.Schedule == HabitSchedule.Recurring && habit.MovedOccurrenceDate == target;

    /// <summary>
    /// The first day on which the habit can still be due: the moved occurrence when it has one, else <see cref="Habit.NextDueDate"/>.
    /// A lookback for a missed occurrence starts here.
    /// </summary>
    public static DateOnly OpenFrom(Habit habit) =>
        habit.Schedule == HabitSchedule.Recurring && habit.MovedOccurrenceDate is { } moved && moved < habit.NextDueDate
            ? moved
            : habit.NextDueDate;

    /// <summary>
    /// The due day to show: the moved occurrence while no live log resolves it, else <see cref="Habit.NextDueDate"/>.
    /// This reads the loaded logs of the habit.
    /// </summary>
    public static DateOnly DisplayDueDate(Habit habit) =>
        DisplayDueDate(habit, date => habit.Logs.Any(log => !log.IsDeleted && log.Date == date && log.Value >= 0));

    /// <summary>The due day to show, with <paramref name="isResolved"/> telling whether a live log exists on a day.</summary>
    public static DateOnly DisplayDueDate(Habit habit, Func<DateOnly, bool> isResolved) =>
        OpenFrom(habit) is var open && open != habit.NextDueDate && !isResolved(open)
            ? open
            : habit.NextDueDate;

    public static bool HasCompletedLogInRange(Habit habit, DateOnly dateFrom, DateOnly dateTo) =>
        HasCompletedLogInRange(habit.Logs, dateFrom, dateTo);

    internal static bool HasCompletedLogInRange(
        IEnumerable<HabitLog> logs,
        DateOnly dateFrom,
        DateOnly dateTo) =>
        logs.Any(l => !l.IsDeleted && l.Date >= dateFrom && l.Date <= dateTo && l.Value > 0);

    public static bool IsOverdueOnDate(
        Habit habit,
        DateOnly referenceDate,
        int weekStartDay = 1,
        bool dueDateResolved = false,
        IReadOnlySet<DateOnly>? resolvedDates = null)
    {
        if (habit.Schedule == HabitSchedule.Flexible || habit.IsBadHabit)
            return false;

        if (habit.Schedule is HabitSchedule.OneTime or HabitSchedule.General)
            return !habit.IsCompleted
                && habit.NextDueDate < referenceDate
                && (!habit.EndDate.HasValue || habit.EndDate.Value >= referenceDate);

        if (IsHabitDueOnDate(habit, referenceDate, weekStartDay))
            return false;

        return HasMissedPastOccurrence(habit, referenceDate, weekStartDay, dueDateResolved, resolvedDates);
    }

    /// <summary>
    /// Checks if the flexible habit still needs completions within the window containing target.
    /// Weekly windows anchor on the owner's <paramref name="weekStartDay"/> (0 = Sunday, 1 = Monday).
    /// </summary>
    public static bool IsFlexibleHabitDueOnDate(Habit habit, DateOnly target, IReadOnlyCollection<HabitLog> logs, int weekStartDay)
    {
        if (habit.Schedule != HabitSchedule.Flexible || habit.FrequencyUnit is null) return false;
        if (target < habit.NextDueDate) return false;
        if (!IsActiveIntervalWeek(habit, target, weekStartDay)) return false;
        return GetRemainingCompletions(habit, target, logs, weekStartDay) > 0;
    }

    /// <summary>
    /// Returns the start of the window containing the target date. Weekly windows anchor on the
    /// owner's <paramref name="weekStartDay"/> (0 = Sunday, 1 = Monday) so the server window matches
    /// the client's WeekStartDay-driven calendars.
    /// </summary>
    public static DateOnly GetWindowStart(Habit habit, DateOnly target, int weekStartDay)
    {
        return habit.FrequencyUnit switch
        {
            FrequencyUnit.Day => target,
            FrequencyUnit.Week => WeekMath.WeekStart(target, weekStartDay),
            FrequencyUnit.Month => new DateOnly(target.Year, target.Month, 1),
            FrequencyUnit.Year => new DateOnly(target.Year, 1, 1),
            _ => target
        };
    }

    /// <summary>
    /// Returns the end of the window containing the target date. Weekly windows anchor on the
    /// owner's <paramref name="weekStartDay"/> (0 = Sunday, 1 = Monday).
    /// </summary>
    public static DateOnly GetWindowEnd(Habit habit, DateOnly target, int weekStartDay)
    {
        return habit.FrequencyUnit switch
        {
            FrequencyUnit.Day => target,
            FrequencyUnit.Week => GetWindowStart(habit, target, weekStartDay).AddDays(6),
            FrequencyUnit.Month => new DateOnly(target.Year, target.Month, DateTime.DaysInMonth(target.Year, target.Month)),
            FrequencyUnit.Year => new DateOnly(target.Year, 12, 31),
            _ => target
        };
    }

    /// <summary>
    /// Count of completion logs (Value > 0) within the window containing target.
    /// Skip logs (Value == 0) are excluded.
    /// </summary>
    public static int GetCompletedInWindow(Habit habit, DateOnly target, IReadOnlyCollection<HabitLog> logs, int weekStartDay)
    {
        if (!IsActiveIntervalWeek(habit, target, weekStartDay))
            return 0;

        var start = GetWindowStart(habit, target, weekStartDay);
        var end = GetWindowEnd(habit, target, weekStartDay);
        return logs.Count(l => l.Date >= start && l.Date <= end && l.Value > 0);
    }

    /// <summary>
    /// Count of skip logs (Value == 0) within the window containing target.
    /// </summary>
    public static int GetSkippedInWindow(Habit habit, DateOnly target, IReadOnlyCollection<HabitLog> logs, int weekStartDay)
    {
        if (!IsActiveIntervalWeek(habit, target, weekStartDay))
            return 0;

        var start = GetWindowStart(habit, target, weekStartDay);
        var end = GetWindowEnd(habit, target, weekStartDay);
        return logs.Count(l => l.Date >= start && l.Date <= end && l.Value == 0);
    }

    /// <summary>
    /// How many more completions are needed in the window containing target.
    /// Skips reduce the target count for the period.
    /// </summary>
    public static int GetRemainingCompletions(Habit habit, DateOnly target, IReadOnlyCollection<HabitLog> logs, int weekStartDay)
    {
        if (!IsActiveIntervalWeek(habit, target, weekStartDay))
            return habit.FrequencyQuantity ?? 1;

        return habit.GetRemainingCompletions(target, logs, weekStartDay);
    }

    public static List<HabitInstanceItem> GetInstances(
        Habit habit,
        DateOnly dateFrom,
        DateOnly dateTo,
        DateOnly userToday,
        int overdueWindowDays = AppConstants.DefaultOverdueWindowDays,
        int weekStartDay = 1)
    {
        if (habit.IsCompleted || habit.Schedule == HabitSchedule.Flexible)
            return [];

        if (dateTo.DayNumber - dateFrom.DayNumber > AppConstants.MaxInstanceHorizonDays)
            dateTo = dateFrom.AddDays(AppConstants.MaxInstanceHorizonDays);

        if (habit.Schedule is HabitSchedule.OneTime or HabitSchedule.General)
            return GetOneTimeTaskInstance(habit, dateFrom, dateTo, userToday);

        return GetRecurringInstances(habit, dateFrom, dateTo, userToday, overdueWindowDays, weekStartDay);
    }

    private static List<HabitInstanceItem> GetOneTimeTaskInstance(
        Habit habit, DateOnly dateFrom, DateOnly dateTo, DateOnly userToday)
    {
        if (habit.NextDueDate < dateFrom || habit.NextDueDate > dateTo)
            return [];

        var log = habit.Logs.FirstOrDefault(l => l.Date == habit.NextDueDate);
        var status = ResolveInstanceStatus(log, habit.NextDueDate, userToday, habit.IsBadHabit);
        return [new HabitInstanceItem(habit.NextDueDate, status, log?.Id)];
    }

    private static List<HabitInstanceItem> GetRecurringInstances(
        Habit habit,
        DateOnly dateFrom,
        DateOnly dateTo,
        DateOnly userToday,
        int overdueWindowDays,
        int weekStartDay)
    {
        var lookbackStart = dateFrom.AddDays(-overdueWindowDays);
        if (lookbackStart < OpenFrom(habit))
            lookbackStart = OpenFrom(habit);

        var scheduledDates = lookbackStart < dateFrom
            ? GetScheduledDates(habit, lookbackStart, dateFrom.AddDays(-1), weekStartDay)
            : [];
        scheduledDates.AddRange(GetPlannedDates(habit, dateFrom, dateTo, weekStartDay));
        var completedLogDatesInRange = habit.Logs
            .Where(l => l.Value > 0 && l.Date >= dateFrom && l.Date <= dateTo)
            .Select(l => l.Date);
        var instanceDates = scheduledDates
            .Concat(completedLogDatesInRange)
            .Distinct()
            .OrderBy(d => d)
            .ToList();
        var logsByDate = habit.Logs
            .GroupBy(l => l.Date)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(l => l.Value > 0).ThenByDescending(l => l.CreatedAtUtc).First());
        var instances = new List<HabitInstanceItem>(instanceDates.Count);

        foreach (var date in instanceDates)
        {
            logsByDate.TryGetValue(date, out var log);
            var status = ResolveInstanceStatus(log, date, userToday, habit.IsBadHabit);
            instances.Add(new HabitInstanceItem(date, status, log?.Id));
        }

        return instances;
    }

    private static InstanceStatus ResolveInstanceStatus(
        HabitLog? log, DateOnly date, DateOnly userToday, bool isBadHabit)
    {
        if (log is not null) return InstanceStatus.Completed;
        if (isBadHabit) return InstanceStatus.Pending;
        if (date < userToday) return InstanceStatus.Overdue;
        return InstanceStatus.Pending;
    }

    /// <summary>
    /// Returns an appropriate lookback window (in days) for overdue detection
    /// based on the habit's frequency unit and quantity.
    /// </summary>
    public static int GetLookbackDays(FrequencyUnit? unit, int qty)
    {
        return unit switch
        {
            FrequencyUnit.Day => qty,
            FrequencyUnit.Week => qty * 7,
            FrequencyUnit.Month => qty * 31,
            FrequencyUnit.Year => Math.Min(qty * 366, 366),
            _ => 7
        };
    }

    /// <summary>
    /// Advances stale bad habit DueDates so they appear on the correct next scheduled day.
    /// </summary>
    public static Expression<Func<Habit, bool>> StaleBadHabitsFor(Guid userId, DateOnly today) =>
        h => h.UserId == userId && h.IsBadHabit
            && (h.Schedule == HabitSchedule.Recurring || h.Schedule == HabitSchedule.Flexible)
            && h.FrequencyQuantity != null && h.NextDueDate < today
            && (!h.EndDate.HasValue || h.EndDate.Value >= today);

    /// <summary>
    /// The in-memory form of <see cref="StaleBadHabitsFor"/> for habits already loaded, so a read compiles no expression.
    /// </summary>
    public static bool IsStaleBadHabit(Habit h, Guid userId, DateOnly today) =>
        h.UserId == userId && h.IsBadHabit
            && (h.Schedule == HabitSchedule.Recurring || h.Schedule == HabitSchedule.Flexible)
            && h.FrequencyQuantity != null && h.NextDueDate < today
            && (!h.EndDate.HasValue || h.EndDate.Value >= today);

    public static async Task AdvanceStaleBadHabitDueDates(
        IGenericRepository<Habit> habitRepository, IUnitOfWork unitOfWork,
        Guid userId, DateOnly today, CancellationToken ct, int weekStartDay = 1)
    {
        var staleBadHabits = await habitRepository.FindTrackedAsync(StaleBadHabitsFor(userId, today), ct);
        if (staleBadHabits.Count > 0)
        {
            foreach (var habit in staleBadHabits)
                habit.CatchUpDueDate(today, weekStartDay);
            await unitOfWork.SaveChangesAsync(ct);
        }
    }

    /// <summary>
    /// The schedule tail shared by <see cref="IsHabitDueOnDate"/> and the recurrence readers:
    /// applies the active-days filter, then resolves the
    /// frequency-unit modulo against <paramref name="anchor"/>. Both callers reach this only after
    /// establishing a non-null <paramref name="unit"/> and their own earliest-date gate.
    /// </summary>
    private static bool MatchesFrequency(
        Habit habit,
        DateOnly target,
        DateOnly anchor,
        FrequencyUnit? unit,
        int qty,
        int weekStartDay,
        DateOnly? intervalAnchor = null)
    {
        if (habit.Days.Count > 0 && !habit.Days.Contains(target.DayOfWeek))
            return false;

        if (!IsActiveIntervalWeek(habit, target, weekStartDay, intervalAnchor))
            return false;

        return unit switch
        {
            FrequencyUnit.Day => qty == 1 || TrueMod(target.DayNumber - anchor.DayNumber, qty) == 0,
            FrequencyUnit.Week => target.DayOfWeek == anchor.DayOfWeek && TrueMod(WeekDiff(target, anchor), qty) == 0,
            FrequencyUnit.Month => habit.MonthDays.Count > 0
                ? IsMonthDaysMatch(habit.MonthDays, target, anchor, qty)
                : IsMonthlyMatch(target, anchor, OwnDayOfMonth(habit, anchor), qty),
            FrequencyUnit.Year => IsYearlyMatch(target, anchor, OwnDayOfMonth(habit, anchor), qty),
            _ => false
        };
    }

    public static bool IsActiveIntervalWeek(
        Habit habit,
        DateOnly target,
        int weekStartDay,
        DateOnly? recurrenceAnchor = null)
    {
        var intervalWeeks = habit.IntervalWeeks ?? 1;
        if (intervalWeeks == 1)
            return true;

        var anchor = recurrenceAnchor ?? habit.ScheduledStartDate ?? habit.NextDueDate;
        var targetWeek = WeekMath.WeekStart(target, weekStartDay);
        var anchorWeek = WeekMath.WeekStart(anchor, weekStartDay);
        return TrueMod(WeekDiff(targetWeek, anchorWeek), intervalWeeks) == 0;
    }

    /// <summary>
    /// The day of the month that the habit repeats on. A short month moves the due date to its last day, so the
    /// anchor day alone would lose day 29, 30 or 31.
    /// </summary>
    private static int OwnDayOfMonth(Habit habit, DateOnly anchor) =>
        habit.OriginalDayOfMonth is { } day && Math.Min(day, DateTime.DaysInMonth(anchor.Year, anchor.Month)) == anchor.Day
            ? day
            : anchor.Day;

    /// <summary>
    /// Monthly match: target day must equal the day of the habit (clamped to last day of month),
    /// and the month interval must align. This prevents anchor drift after short months
    /// (e.g., Jan 31 anchor still fires on Mar 31, not Mar 28).
    /// </summary>
    private static bool IsMonthlyMatch(DateOnly target, DateOnly anchor, int day, int qty)
    {
        var expectedDay = Math.Min(day, DateTime.DaysInMonth(target.Year, target.Month));
        return target.Day == expectedDay && TrueMod(MonthDiff(target, anchor), qty) == 0;
    }

    /// <summary>
    /// Month-days match: the target falls on a chosen day of the month (a missing day falls on the month's
    /// last day), and the month interval aligns with the anchor's month.
    /// </summary>
    private static bool IsMonthDaysMatch(IReadOnlyCollection<int> monthDays, DateOnly target, DateOnly anchor, int qty) =>
        MonthDaySchedule.Matches(monthDays, target) && TrueMod(MonthDiff(target, anchor), qty) == 0;

    /// <summary>
    /// Yearly match: same month and day with interval alignment.
    /// A Feb 29 habit fires on Feb 28 in a year that is not a leap year.
    /// </summary>
    private static bool IsYearlyMatch(DateOnly target, DateOnly anchor, int day, int qty) =>
        TrueMod(target.Year - anchor.Year, qty) == 0
        && target.Month == anchor.Month
        && target.Day == Math.Min(day, DateTime.DaysInMonth(target.Year, target.Month));

    private static int TrueMod(int n, int m)
    {
        return ((n % m) + m) % m;
    }

    private static int WeekDiff(DateOnly a, DateOnly b)
    {
        var dayDiff = a.DayNumber - b.DayNumber;
        return dayDiff / 7;
    }

    private static int MonthDiff(DateOnly a, DateOnly b)
    {
        return (a.Year - b.Year) * 12 + (a.Month - b.Month);
    }
}
