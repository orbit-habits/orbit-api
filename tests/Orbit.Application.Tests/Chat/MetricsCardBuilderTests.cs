using FluentAssertions;
using Orbit.Application.Chat;
using Orbit.Application.Habits.Queries;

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

    [Fact]
    public void TryExtractDirective_NoDirective_ReturnsFalse()
    {
        var found = MetricsCardBuilder.TryExtractDirective("Your week is ready.", out var stripped);

        found.Should().BeFalse();
        stripped.Should().Be("Your week is ready.");
    }

    [Fact]
    public void TryExtractDirective_TwoTokens_StripsBothAndReturnsOneSignal()
    {
        var found = MetricsCardBuilder.TryExtractDirective(
            "Your week:\n[[orbit:metrics]]\n[[ORBIT:METRICS]]",
            out var stripped);

        found.Should().BeTrue();
        stripped.Should().Be("Your week:");
    }

    [Fact]
    public void TryExtractDirective_MidSentence_RemovesDoubleSpace()
    {
        var found = MetricsCardBuilder.TryExtractDirective(
            "Here is [[orbit:metrics]] your overview.",
            out var stripped);

        found.Should().BeTrue();
        stripped.Should().Be("Here is your overview.");
    }

    private static RetrospectiveMetrics Metrics(
        int completionRate = 0,
        int totalCompletions = 0,
        int totalScheduled = 0,
        int activeDays = 0,
        int currentStreak = 0,
        int bestStreak = 0) =>
        new(
            completionRate,
            totalCompletions,
            totalScheduled,
            activeDays,
            7,
            currentStreak,
            bestStreak,
            0,
            new int[7],
            [],
            []);
}
