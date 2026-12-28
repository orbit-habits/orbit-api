using System.Text.Json;
using FluentAssertions;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Services;

/// <summary>
/// The cases are the same file as <c>packages/shared/src/__tests__/fixtures/habit-turns.json</c> of the apps.
/// </summary>
public class HabitTurnsTests
{
    public sealed record TurnCase(
        string Name,
        FrequencyUnit? Unit,
        DateOnly Start,
        DateOnly Today,
        DateOnly[] Logs,
        string Turns,
        int Current,
        int Longest,
        decimal Rate,
        int Quantity = 1,
        int WeekStart = 1,
        int? IntervalWeeks = null,
        int[]? MonthDays = null,
        DayOfWeek[]? Days = null,
        bool Flexible = false,
        bool Bad = false,
        DateOnly? End = null,
        DateOnly? LegacyDue = null,
        DateOnly? Moved = null,
        DateOnly[]? SetAside = null);

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    private static readonly IReadOnlyList<TurnCase> AllCases = JsonSerializer.Deserialize<List<TurnCase>>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "habit-turns.json")), Options)!;

    public static TheoryData<string> CaseNames => new(AllCases.Select(turnCase => turnCase.Name));

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void EachTurnAndTheThreeNumbersFollowTheRepeatOfTheHabit(string name)
    {
        var turnCase = AllCases.Single(candidate => candidate.Name == name);
        var habit = Habit.Create(new HabitCreateParams(
            turnCase.Unit is null ? HabitSchedule.OneTime : turnCase.Flexible ? HabitSchedule.Flexible : HabitSchedule.Recurring,
            Guid.NewGuid(),
            name,
            turnCase.Unit,
            turnCase.Unit is null ? null : turnCase.Quantity,
            DueDate: turnCase.Start,
            Days: turnCase.Days,
            MonthDays: turnCase.MonthDays,
            IntervalWeeks: turnCase.IntervalWeeks,
            IsBadHabit: turnCase.Bad,
            EndDate: turnCase.End)).Value;
        if (turnCase.LegacyDue is { } legacyDue)
        {
            Set(habit, nameof(Habit.CreatedAtUtc), turnCase.Start.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
            Set(habit, nameof(Habit.ScheduledStartDate), null);
            Set(habit, nameof(Habit.NextDueDate), legacyDue);
        }
        Set(habit, nameof(Habit.MovedOccurrenceDate), turnCase.Moved);
        habit.SetAside(turnCase.SetAside ?? []);
        var logs = turnCase.Logs.Select(date => new HabitMetricLog(habit.Id, date, 1, false)).ToList();

        var start = HabitMetricsCalculator.ResolveHabitStartDate(habit, logs, turnCase.WeekStart, null);
        var turns = HabitTurns.NewestFirst(habit, turnCase.Logs, turnCase.Today, start, turnCase.WeekStart);
        var metrics = HabitMetricsCalculator.CalculateProjected(habit, logs, turnCase.Today, turnCase.WeekStart);

        string.Concat(turns.AsEnumerable().Reverse().Select(turn => turn.State.ToString()[0])).Should().Be(turnCase.Turns);
        (metrics.CurrentStreak, metrics.LongestStreak, metrics.MonthlyCompletionRate)
            .Should().Be((turnCase.Current, turnCase.Longest, turnCase.Rate));
    }

    [Fact]
    public void TheSevenDayRateOfAMonthlyHabitReadsItsLastClosedMonth()
    {
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, Guid.NewGuid(), "Budget",
            FrequencyUnit.Month, 1, DueDate: new DateOnly(2026, 9, 10))).Value;
        var logs = new[] { new DateOnly(2026, 9, 10), new DateOnly(2026, 10, 10), new DateOnly(2026, 11, 10) }
            .Select(date => new HabitMetricLog(habit.Id, date, 1, false)).ToList();

        HabitMetricsCalculator.CalculateProjected(habit, logs, new DateOnly(2026, 12, 20), 1)
            .WeeklyCompletionRate.Should().Be(100);
    }

    [Fact]
    public void AHabitWithNoClosedTurnHasNoRateToShow()
    {
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, Guid.NewGuid(), "Budget",
            FrequencyUnit.Month, 1, DueDate: new DateOnly(2026, 12, 10))).Value;

        var metrics = HabitMetricsCalculator.CalculateProjected(habit, [], new DateOnly(2026, 12, 20), 1);
        var card = Orbit.Application.Chat.MetricsCardBuilder.BuildHabit(metrics);

        metrics.HasRate.Should().BeFalse();
        (card.WeeklyCompletionRate, card.MonthlyCompletionRate).Should().Be((null, null));
    }

    private static void Set(Habit habit, string property, object? value) =>
        typeof(Habit).GetProperty(property)!.SetValue(habit, value);
}
