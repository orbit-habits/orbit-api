using FluentAssertions;
using Orbit.Domain.Enums;
using Orbit.Domain.Models;

namespace Orbit.Domain.Tests.Models;

public class HabitSetupSuggestionMergeTests
{
    private static readonly DayOfWeek[] Weekdays = [DayOfWeek.Monday, DayOfWeek.Friday];

    private static HabitSetupSuggestion Schedule() =>
        new("R", FrequencyUnit.Day, 1, Weekdays, false, null, "07:00", [], [], IsComplete: false);

    private static HabitSetupSuggestion Details(string[] subHabits, string[] checklist) =>
        new(null, null, null, [], false, null, null, subHabits, checklist, IsComplete: false);

    [Fact]
    public void Merge_ScheduleAndSubHabits_ReturnsTheWholeSetupInTheOldShape()
    {
        var merged = HabitSetupSuggestion.Merge(Schedule(), Details(["Brush teeth", "Shower"], []));

        merged.Should().BeEquivalentTo(new HabitSetupSuggestion(
            "R", FrequencyUnit.Day, 1, Weekdays, false, null, "07:00",
            ["Brush teeth", "Shower"], [], IsComplete: true));
    }

    [Fact]
    public void Merge_ScheduleAndChecklist_KeepsTheChecklist()
    {
        var merged = HabitSetupSuggestion.Merge(Schedule(), Details([], ["Cheese", "Bread"]));

        merged.ChecklistItems.Should().Equal("Cheese", "Bread");
        merged.SubHabits.Should().BeEmpty();
        merged.IsComplete.Should().BeTrue();
    }

    [Fact]
    public void Merge_DetailsWithBothLists_KeepsOnlyTheSubHabits()
    {
        var merged = HabitSetupSuggestion.Merge(Schedule(), Details(["Shower"], ["Soap"]));

        merged.SubHabits.Should().Equal("Shower");
        merged.ChecklistItems.Should().BeEmpty();
    }

    [Fact]
    public void Merge_TakesTheScheduleFieldsOnlyFromTheScheduleAnswer()
    {
        var details = Details([], ["Eggs"]) with { Emoji = "X", FrequencyUnit = FrequencyUnit.Year, DueTime = "01:00" };

        var merged = HabitSetupSuggestion.Merge(Schedule(), details);

        merged.Emoji.Should().Be("R");
        merged.FrequencyUnit.Should().Be(FrequencyUnit.Day);
        merged.DueTime.Should().Be("07:00");
    }
}
