using FluentAssertions;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Services;

/// <summary>
/// Only a weekly, monthly or yearly repeat, or a repeat of several days, counts in a new way. Random habits of every other
/// kind must give the numbers of the old calculator. The record of a habit to avoid also waits for the end of a clean day
/// that is not over, so then it is the old record or one less. <c>HabitMetricsCalculatorTests</c> holds its exact cases.
/// </summary>
public class HabitTurnsUnchangedTests
{
    private const int HabitsOfEachKind = 4000;
    private static readonly DateOnly Origin = new(2024, 1, 1);

    [Theory]
    [InlineData("daily")]
    [InlineData("weekdays")]
    [InlineData("weekdaysWithInterval")]
    [InlineData("monthDays")]
    [InlineData("flexible")]
    [InlineData("flexibleWithInterval")]
    [InlineData("oneTime")]
    [InlineData("general")]
    public void ARandomHabitKeepsItsNumbers(string kind)
    {
        var random = new Random(kind.Sum(letter => letter) * 7919);
        var sameRates = 0;
        for (var index = 0; index < HabitsOfEachKind; index++)
        {
            var (habit, logs, today, weekStartDay) = Sample(random, kind);
            var before = HabitMetricsBeforeTurns.CalculateProjected(
                habit, logs, today, weekStartDay, TimeZoneInfo.Utc, out var logStartBefore);

            var now = HabitMetricsCalculator.CalculateProjected(
                habit, logs, today, weekStartDay, TimeZoneInfo.Utc, out var logStart);

            var weekly = HabitMetricsBeforeTurns.RateOfSettled(habit, logs, today, weekStartDay, TimeZoneInfo.Utc, 7);
            var monthly = HabitMetricsBeforeTurns.RateOfSettled(habit, logs, today, weekStartDay, TimeZoneInfo.Utc, 30);
            if (weekly.SameAsBefore)
                weekly.Rate.Should().Be(before.WeeklyCompletionRate);
            if (monthly.SameAsBefore)
                monthly.Rate.Should().Be(before.MonthlyCompletionRate);
            sameRates += monthly.SameAsBefore ? 1 : 0;
            var expected = before with
            {
                WeeklyCompletionRate = weekly.Rate ?? 0,
                MonthlyCompletionRate = monthly.Rate ?? 0,
                HasRate = monthly.Rate is not null
            };
            if (HasAnUnfinishedCleanDay(habit, logs, today, weekStartDay))
            {
                now.LongestStreak.Should().BeOneOf(before.LongestStreak, before.LongestStreak - 1);
                expected = expected with { LongestStreak = now.LongestStreak };
            }
            if (now != expected || logStart != logStartBefore)
                now.Should().Be(expected, "log start {0} was {1}: {2}", logStart, logStartBefore, Describe(habit, logs, today, weekStartDay));
            logStart.Should().Be(logStartBefore);
        }

        sameRates.Should().BeGreaterThan(HabitsOfEachKind / 10);
    }

    [Fact]
    public void AHabitToAvoidWithNoSlipLeavesTheDayThatIsNotOverOutOfItsRecord()
    {
        var habit = Habit.Create(new HabitCreateParams(
            HabitSchedule.Recurring, Guid.NewGuid(), "Sugar", FrequencyUnit.Day, 1,
            DueDate: Origin, IsBadHabit: true)).Value;
        Set(habit, nameof(Habit.CreatedAtUtc), Origin.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        var today = Origin.AddDays(20);

        var before = HabitMetricsBeforeTurns.CalculateProjected(habit, [], today, 1, TimeZoneInfo.Utc, out _);
        var now = HabitMetricsCalculator.CalculateProjected(habit, [], today, 1, TimeZoneInfo.Utc, out _);

        before.LongestStreak.Should().Be(21);
        now.LongestStreak.Should().Be(20);
        now.CurrentStreak.Should().Be(before.CurrentStreak);
    }

    private static (Habit Habit, List<HabitMetricLog> Logs, DateOnly Today, int WeekStartDay) Sample(Random random, string kind)
    {
        var flexible = kind.StartsWith("flexible", StringComparison.Ordinal);
        var schedule = flexible ? HabitSchedule.Flexible
            : kind == "oneTime" ? HabitSchedule.OneTime
            : kind == "general" ? HabitSchedule.General
            : HabitSchedule.Recurring;
        FrequencyUnit? unit = schedule is HabitSchedule.OneTime or HabitSchedule.General ? null
            : flexible ? (FrequencyUnit)random.Next(4)
            : kind == "monthDays" ? FrequencyUnit.Month
            : FrequencyUnit.Day;
        var start = Origin.AddDays(random.Next(60));
        var bad = kind != "general" && random.Next(3) == 0;
        var habit = Habit.Create(new HabitCreateParams(
            schedule, Guid.NewGuid(), kind, unit,
            unit is null ? null : flexible ? random.Next(1, 5) : kind == "monthDays" ? random.Next(1, 4) : 1,
            DueDate: start,
            Days: kind.StartsWith("weekdays", StringComparison.Ordinal) ? RandomDays(random) : null,
            MonthDays: kind == "monthDays" ? [random.Next(1, 15), random.Next(15, 32)] : null,
            IntervalWeeks: kind.EndsWith("Interval", StringComparison.Ordinal) ? random.Next(2, 5) : null,
            IsBadHabit: bad)).Value;
        start = habit.NextDueDate;
        var today = start.AddDays(random.Next(20) == 0 ? random.Next(900, 1500) : random.Next(-5, 120));
        if (unit is not null && random.Next(4) == 0)
            Set(habit, nameof(Habit.EndDate), start.AddDays(random.Next(90)));
        var due = start.AddDays(random.Next(60));
        Set(habit, nameof(Habit.CreatedAtUtc), start.AddDays(random.Next(-10, 3)).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        if (unit is not null)
            Set(habit, nameof(Habit.NextDueDate), due);
        if (random.Next(3) == 0)
            Set(habit, nameof(Habit.ScheduledStartDate), null);
        if (schedule == HabitSchedule.Recurring && random.Next(3) == 0)
            Set(habit, nameof(Habit.MovedOccurrenceDate), today.AddDays(-random.Next(10)));

        var lastLog = today.AddDays(unit is null ? 0 : 10);
        return (habit, RandomLogs(random, habit, start.AddDays(-12), lastLog), today, random.Next(2));
    }

    private static bool HasAnUnfinishedCleanDay(Habit habit, List<HabitMetricLog> logs, DateOnly today, int weekStartDay)
    {
        if (!habit.IsBadHabit)
            return false;
        var start = HabitMetricsCalculator.ResolveHabitStartDate(habit, logs, weekStartDay, TimeZoneInfo.Utc);
        return HabitTurns.CountedNewestFirst(habit,
                logs.Where(log => !log.IsDeleted && log.Value > 0).Select(log => log.Date), today, start, weekStartDay)
            .Any(turn => turn.State == HabitTurnState.Done && turn.Start == turn.End && turn.End >= today
                && !(turn.Start > habit.EndDate));
    }

    private static List<HabitMetricLog> RandomLogs(Random random, Habit habit, DateOnly from, DateOnly to)
    {
        var copies = habit.Schedule == HabitSchedule.Flexible ? 2 : 1;
        var density = random.Next(4) switch { 0 => 100, 1 => 85, 2 => 50, _ => 10 };
        var logs = new List<HabitMetricLog>();
        for (var date = from; date <= to; date = date.AddDays(1))
        {
            for (var copy = 0; copy < copies; copy++)
            {
                if (random.Next(100) < density)
                    logs.Add(new HabitMetricLog(habit.Id, date, random.Next(12) == 0 ? 0 : 1, false));
            }
        }

        return logs;
    }

    private static List<DayOfWeek> RandomDays(Random random) =>
        Enum.GetValues<DayOfWeek>().OrderBy(_ => random.Next()).Take(random.Next(1, 6)).ToList();

    private static void Set(Habit habit, string property, object? value) =>
        typeof(Habit).GetProperty(property)!.SetValue(habit, value);

    private static string Describe(Habit habit, List<HabitMetricLog> logs, DateOnly today, int weekStartDay) =>
        FormattableString.Invariant($"{habit.Schedule} {habit.FrequencyQuantity} {habit.FrequencyUnit} days [{string.Join(' ', habit.Days)}] month days [{string.Join(' ', habit.MonthDays)}] interval {habit.IntervalWeeks} avoid {habit.IsBadHabit} start {habit.ScheduledStartDate:O} created {habit.CreatedAtUtc:O} due {habit.NextDueDate:O} end {habit.EndDate:O} moved {habit.MovedOccurrenceDate:O} today {today:O} week {weekStartDay} logs [{string.Join(' ', logs.Select(log => FormattableString.Invariant($"{log.Date:MM-dd}={log.Value}")))}]");
}
