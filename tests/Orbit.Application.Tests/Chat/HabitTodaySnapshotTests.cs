using FluentAssertions;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;

namespace Orbit.Application.Tests.Chat;

public class HabitTodaySnapshotTests
{
    private static readonly Guid UserId = Guid.NewGuid();
    private static readonly DateOnly Today = new(2026, 12, 16);

    [Fact]
    public void Build_SeparatesDueTodayFromLateAndLeavesOutFutureAndGeneral()
    {
        var due = Daily("Meditate", Today);
        var late = OneTime("Floss", Today.AddDays(-2));
        var future = Daily("Taxes", Today.AddDays(5));
        var general = Habit.Create(new HabitCreateParams(HabitSchedule.General, UserId, "Read", null, null, Today)).Value;

        var facts = TestCards.Snapshot([due, late, future, general], Today);

        facts.TodayIds.Should().Equal(due.Id);
        facts.OverdueIds.Should().Equal(late.Id);
        facts.DoneTodayIds.Should().BeEmpty();
    }

    [Fact]
    public void Build_KeepsLoggedDailyAndWeeklyHabitsOnTheDayAsDone()
    {
        var daily = Daily("Water", Today);
        var weekly = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, UserId, "Walk", FrequencyUnit.Week, 1, Today)).Value;
        var monthly = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, UserId, "Budget", FrequencyUnit.Month, 1, Today.AddDays(3))).Value;
        foreach (var habit in new[] { daily, weekly, monthly })
            habit.Log(Today).IsSuccess.Should().BeTrue();

        var facts = TestCards.Snapshot([daily, weekly, monthly], Today);

        facts.TodayIds.Should().BeEquivalentTo([daily.Id, weekly.Id]);
        facts.DoneTodayIds.Should().BeEquivalentTo([daily.Id, weekly.Id, monthly.Id]);
    }

    [Fact]
    public void Build_AFinishedTaskOfTodayStaysOnTheDayAsDone()
    {
        var task = OneTime("Finished project", Today);
        task.Log(Today).IsSuccess.Should().BeTrue();

        var facts = TestCards.Snapshot([task], Today);

        facts.TodayIds.Should().Equal(task.Id);
        facts.DoneTodayIds.Should().Equal(task.Id);
    }

    [Fact]
    public void Build_ASlipOfABadHabitIsNotDone()
    {
        var bad = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, UserId, "Smoking", FrequencyUnit.Day, 1, Today, IsBadHabit: true)).Value;
        bad.Log(Today).Value.IsSlip.Should().BeTrue();

        TestCards.Snapshot([bad], Today).DoneTodayIds.Should().BeEmpty();
    }

    private static Habit Daily(string title, DateOnly due) =>
        Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, UserId, title, FrequencyUnit.Day, 1, due)).Value;

    private static Habit OneTime(string title, DateOnly due) =>
        Habit.Create(new HabitCreateParams(HabitSchedule.OneTime, UserId, title, null, null, due)).Value;
}
