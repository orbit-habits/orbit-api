using Orbit.Application.Habits.Services;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;

namespace Orbit.Application.Chat.Loop;

/// <summary>What was planned and what was done for each habit and day. The picture of the account and the history tool count the same way.</summary>
internal sealed record HabitDay(Habit Habit, DateOnly Date, bool Planned, bool Done);

internal static class HabitRecords
{
    /// <summary>
    /// The planned days and the recorded days of <paramref name="habits"/>, whose logs are loaded for the period. A flexible
    /// habit has no planned day: its plan is a count for each period. A bad habit has no plan: each record is a slip.
    /// </summary>
    public static IEnumerable<HabitDay> Read(IEnumerable<Habit> habits, DateOnly from, DateOnly to, TimeZoneInfo zone, int weekStartDay)
    {
        foreach (var habit in habits)
        {
            var done = habit.Logs.Where(log => !log.IsDeleted && log.Value > 0 && log.Date >= from && log.Date <= to)
                .Select(log => log.Date).ToHashSet();
            var planned = habit.IsBadHabit || habit.Schedule is HabitSchedule.Flexible or HabitSchedule.General ? []
                : HabitScheduleService.GetHistoricalScheduledDates(habit, from, to, zone, weekStartDay).ToHashSet();
            foreach (var date in planned.Union(done).Order())
                yield return new HabitDay(habit, date, planned.Contains(date), done.Contains(date));
        }
    }

    public static DateOnly WeekStart(DateOnly date, int weekStartDay) => date.AddDays(-((7 + (int)date.DayOfWeek - weekStartDay) % 7));

    /// <summary>
    /// The plan of a flexible habit in the period: "4 times a week" asks for 16 in 28 days. A part of a week, a month or a year
    /// counts by its days. A record beyond the plan of its own week does not make up for a week that was missed. It is
    /// empty for a habit that has planned days or no plan.
    /// </summary>
    public static FlexiblePlan Plan(Habit habit, IEnumerable<HabitDay> days, DateOnly from, DateOnly to, TimeZoneInfo zone, int weekStartDay)
    {
        if (habit.Schedule != HabitSchedule.Flexible || habit.IsBadHabit) return default;
        var madeOn = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(habit.CreatedAtUtc, DateTimeKind.Utc), zone));
        var asked = new Dictionary<DateOnly, (int Days, int Length)>();
        for (var date = madeOn > from ? madeOn : from; date <= to && (habit.EndDate is not { } end || date <= end); date = date.AddDays(1))
        {
            if (!HabitScheduleService.IsActiveIntervalWeek(habit, date, weekStartDay)) continue;
            var start = HabitScheduleService.GetWindowStart(habit, date, weekStartDay);
            var length = HabitScheduleService.GetWindowEnd(habit, date, weekStartDay).DayNumber - start.DayNumber + 1;
            asked[start] = (asked.GetValueOrDefault(start).Days + 1, length);
        }
        var times = habit.FrequencyQuantity ?? 1;
        var total = (int)Math.Round(asked.Values.Sum(window => (decimal)times * window.Days / window.Length), MidpointRounding.AwayFromZero);
        var kept = days.Where(day => day.Done).GroupBy(day => HabitScheduleService.GetWindowStart(habit, day.Date, weekStartDay))
            .Sum(week => asked.TryGetValue(week.Key, out var window) ? Math.Min(week.Count(), (int)Math.Ceiling((decimal)times * window.Days / window.Length)) : 0);
        return new(total, Math.Min(kept, total));
    }

    /// <summary>
    /// "12 of 20 (60%)" for a plan, or "12" for records with no plan. <paramref name="plan"/> is the plan of a flexible habit:
    /// when one week had more records than its plan and another had less, the text names what was missed.
    /// </summary>
    public static string Count(IReadOnlyCollection<HabitDay> days, FlexiblePlan plan = default)
    {
        var records = days.Count(day => day.Done);
        var planned = plan.Asked > 0 ? plan.Asked : days.Count(day => day.Planned);
        if (planned == 0) return records.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var done = plan.Asked > 0 ? plan.Kept : days.Count(day => day.Done && day.Planned);
        var share = Math.Round(100m * done / planned);
        return plan.Asked > 0 && records > done && done < planned
            ? $"{records} done, but {planned - done} of the {planned} planned were missed in the weaker weeks ({share}% kept)"
            : $"{done} of {planned} ({share}%)";
    }
}

/// <summary>How many times a flexible habit is asked for in a period, and how many of these the person did.</summary>
internal readonly record struct FlexiblePlan(int Asked, int Kept);
