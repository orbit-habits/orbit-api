using FluentAssertions;
using Orbit.Application.Chat;

namespace Orbit.Application.Tests.Chat;

public class MetricsCardBuilderTests
{
    [Fact]
    public void BuildPeriod_KeepsTheOneHabitThatTheTotalCounts()
    {
        var window = new Orbit.Domain.Models.ReadWindow(new(2026, 12, 9), new(2026, 12, 15));
        var metrics = new Orbit.Domain.Models.PeriodHabitMetrics(window, 5, 5, 0, 0, null, 0, 0);
        var habitId = Guid.NewGuid();

        var card = MetricsCardBuilder.BuildPeriod(new PeriodTotalCard("positiveLogRecords", "records", 5, metrics,
            new("day", []), habitId, HabitTitle: "Water"));

        card.HabitId.Should().Be(habitId);
        card.HabitTitle.Should().Be("Water");
        MetricsCardBuilder.BuildPeriod(new PeriodTotalCard("positiveLogRecords", "records", 5, metrics, new("day", [])))
            .HabitTitle.Should().BeNull();
    }
}
