using FluentAssertions;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;

namespace Orbit.Domain.Tests.Entities;

public sealed class HabitCompletionPeriodTests
{
    private static Habit Of(FrequencyUnit unit) =>
        Habit.Create(new HabitCreateParams(HabitSchedule.Flexible, Guid.NewGuid(), "Read", unit, 3, new DateOnly(2026, 4, 3))).Value;

    [Theory]
    [InlineData(FrequencyUnit.Week, 1, "2026-03-30", "2026-04-05")]
    [InlineData(FrequencyUnit.Week, 0, "2026-03-29", "2026-04-04")]
    [InlineData(FrequencyUnit.Month, 1, "2026-04-01", "2026-04-30")]
    [InlineData(FrequencyUnit.Year, 1, "2026-01-01", "2026-12-31")]
    [InlineData(FrequencyUnit.Day, 1, "2026-04-03", "2026-04-03")]
    public void CompletionPeriod_IsTheWeekMonthOrYearOfTheDate(FrequencyUnit unit, int weekStartDay, string start, string end)
    {
        var (first, last) = Of(unit).CompletionPeriod(new DateOnly(2026, 4, 3), weekStartDay);

        first.Should().Be(DateOnly.Parse(start));
        last.Should().Be(DateOnly.Parse(end));
    }
}
