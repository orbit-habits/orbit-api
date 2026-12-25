using FluentAssertions;
using Orbit.Application.Chat;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;

namespace Orbit.Application.Tests.Chat;

public class HabitListCardBuilderTests
{
    private static readonly Guid UserId = Guid.NewGuid();
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);

    private static Habit CreateHabit(
        string title,
        DateOnly dueDate,
        int position = 0,
        bool isGeneral = false,
        bool isBadHabit = false,
        Guid? parentId = null,
        string? emoji = null)
    {
        var habit = Habit.Create(new HabitCreateParams(isGeneral ? HabitSchedule.General : HabitSchedule.Recurring,
            UserId, title,
            isGeneral ? null : FrequencyUnit.Day,
            isGeneral ? null : 1,
            DueDate: dueDate,
            IsBadHabit: isBadHabit,
            ParentHabitId: parentId,
            Emoji: emoji)).Value;
        habit.SetPosition(position);
        return habit;
    }

    [Fact]
    public void TryExtractScope_AllDirective_ReturnsScope()
    {
        var found = HabitListCardBuilder.TryExtractScope("All of them:\n[[ORBIT:HABITS:ALL]]", out var scope, out _);

        found.Should().BeTrue();
        scope.Should().Be(HabitListCardBuilder.ScopeAll);
    }

    [Fact]
    public void Build_TodayScope_IncludesDueTodayAndOverdue_ExcludesFutureAndGeneral()
    {
        var dueToday = CreateHabit("Meditate", Today, position: 0);
        var overdue = CreateHabit("Floss", Today.AddDays(-2), position: 1);
        var future = CreateHabit("Taxes", Today.AddDays(5), position: 2);
        var general = CreateHabit("Read", Today, position: 3, isGeneral: true);

        var card = HabitListCardBuilder.Build([dueToday, overdue, future, general], Today, HabitListCardBuilder.ScopeToday);

        var titles = card.Items.Select(item => item.Title).ToList();
        titles.Should().Contain("Meditate");
        titles.Should().Contain("Floss");
        titles.Should().NotContain("Taxes");
        titles.Should().NotContain("Read");
    }

    [Fact]
    public void Build_TodayScope_KeepsLoggedDailyAndWeeklyHabitsDone()
    {
        var daily = CreateHabit("Water", Today);
        daily.Log(Today).IsSuccess.Should().BeTrue();
        var weekly = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring,
            UserId, "Walk", FrequencyUnit.Week, 1, DueDate: Today)).Value;
        weekly.Log(Today).IsSuccess.Should().BeTrue();
        var monthly = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring,
            UserId, "Budget", FrequencyUnit.Month, 1, DueDate: Today.AddDays(3))).Value;
        monthly.Log(Today).IsSuccess.Should().BeTrue();

        var habits = new[] { daily, weekly, monthly };
        var logDays = habits.SelectMany(habit => habit.Logs.Select(log => new Orbit.Domain.Interfaces.HabitScheduleLogDay(
            habit.Id, log.Date, log.Value > 0 ? 1 : 0, log.Value == 0 ? 1 : 0, true))).ToList();
        var facts = HabitTodaySnapshot.Build(habits, Today, 1, logDays, new HashSet<Guid>());
        var card = HabitListCardBuilder.Build(habits, Today, HabitListCardBuilder.ScopeToday, facts, supportsDoneStatus: true);

        card.Items.Select(item => item.Title).Should().BeEquivalentTo(["Water", "Walk"]);
        card.Items.Should().OnlyContain(item => item.Status == "done");
    }

    [Fact]
    public void Build_BadHabitSlipToday_DoesNotMarkCardOrPromptDone()
    {
        var bad = CreateHabit("Smoking", Today, isBadHabit: true);
        var slip = bad.Log(Today).Value;
        slip.IsSlip.Should().BeTrue();

        var card = HabitListCardBuilder.Build([bad], Today, HabitListCardBuilder.ScopeAll, supportsDoneStatus: true);
        var facts = HabitTodaySnapshot.FromLoadedHabits([bad], Today);

        card.Items.Single().Status.Should().NotBe(HabitListCardBuilder.StatusDone);
        facts.DoneTodayIds.Should().NotContain(bad.Id);
    }

    [Fact]
    public void Build_TodayScope_IncludesAncestorOfDueChild_WithDepth()
    {
        var parent = CreateHabit("Before Bed", Today.AddDays(10), position: 0);
        var dueChild = CreateHabit("Brush teeth", Today, position: 0, parentId: parent.Id);

        var card = HabitListCardBuilder.Build([parent, dueChild], Today, HabitListCardBuilder.ScopeToday);

        var parentItem = card.Items.Single(item => item.Title == "Before Bed");
        var childItem = card.Items.Single(item => item.Title == "Brush teeth");
        parentItem.Depth.Should().Be(0);
        childItem.Depth.Should().Be(1);
        card.Items.Should().HaveCount(2);
    }

    [Fact]
    public void Build_Remaining_ExcludesDoneAncestorAndKeepsDueChild()
    {
        var parent = Habit.Create(new HabitCreateParams(HabitSchedule.OneTime,
            UserId, "Finished project", null, null, DueDate: Today)).Value;
        parent.Log(Today).IsSuccess.Should().BeTrue();
        var child = CreateHabit("Review notes", Today, parentId: parent.Id);
        var habits = new[] { parent, child };
        var facts = HabitTodaySnapshot.FromLoadedHabits(habits, Today);

        var card = HabitListCardBuilder.Build(
            habits, Today, HabitListCardBuilder.ScopeToday, facts,
            supportsDoneStatus: true, remaining: true);

        card.Items.Should().ContainSingle();
        card.Items[0].Title.Should().Be("Review notes");
        card.Items[0].Depth.Should().Be(0);
    }

    [Fact]
    public void Build_AllScope_IncludesEveryActiveHabit()
    {
        var dueToday = CreateHabit("Meditate", Today, position: 0);
        var future = CreateHabit("Taxes", Today.AddDays(5), position: 1);
        var general = CreateHabit("Read", Today, position: 2, isGeneral: true);

        var card = HabitListCardBuilder.Build([dueToday, future, general], Today, HabitListCardBuilder.ScopeAll);

        card.Items.Should().HaveCount(3);
        card.Items.Single(item => item.Title == "Read").Status.Should().Be(HabitListCardBuilder.StatusGeneral);
        card.Items.Single(item => item.Title == "Taxes").Status.Should().Be(HabitListCardBuilder.StatusNone);
    }

    [Theory]
    [InlineData(true, HabitListCardBuilder.StatusDone)]
    [InlineData(false, HabitListCardBuilder.StatusNone)]
    public void Build_CompletedGeneralAncestor_UsesStoredCompletionOnLaterDays(bool supportsDone, string expected)
    {
        var parent = CreateHabit("Parent", Today.AddDays(-1), isGeneral: true);
        var child = CreateHabit("Child", Today, isGeneral: true, parentId: parent.Id);
        parent.Log(Today.AddDays(-1)).IsSuccess.Should().BeTrue();
        typeof(Habit).GetProperty(nameof(Habit.IsCompleted))!.SetValue(parent, true);

        var card = HabitListCardBuilder.Build([parent, child], Today, HabitListCardBuilder.ScopeAll,
            supportsDoneStatus: supportsDone);

        card.Items.Single(item => item.Id == parent.Id.ToString()).Status.Should().Be(expected);
        card.Items.Single(item => item.Id == child.Id.ToString()).Status.Should().Be(HabitListCardBuilder.StatusGeneral);
        parent.Unlog(Today.AddDays(-1)).IsSuccess.Should().BeTrue();
        HabitListCardBuilder.Build([parent, child], Today, HabitListCardBuilder.ScopeAll,
            supportsDoneStatus: supportsDone).Items.Single(item => item.Id == parent.Id.ToString())
            .Status.Should().Be(HabitListCardBuilder.StatusGeneral);
    }
}
