using FluentAssertions;
using Orbit.Application.Habits.Services;
using Orbit.Domain.ValueObjects;

namespace Orbit.Application.Tests.Chat;

public sealed class RepeatReminderClockTests
{
    [Fact]
    public void UnrepresentableNextOccurrence_ReturnsNull()
    {
        var anchorAtUtc = new DateTime(9999, 12, 31, 23, 50, 0, DateTimeKind.Utc);
        ((DateTime?)RepeatReminderClock.Next(anchorAtUtc, new(15), TimeZoneInfo.Utc)).Should().BeNull();
    }

    [Fact]
    public void UnrepresentableActiveWindow_ReturnsNull()
    {
        var instantAtUtc = new DateTime(9999, 12, 31, 20, 0, 0, DateTimeKind.Utc);
        ((DateTime?)RepeatReminderClock.MoveIntoWindow(instantAtUtc, new(15, new(8, 0), new(20, 0)), TimeZoneInfo.Utc))
            .Should().BeNull();
    }

    [Fact]
    public void UnrepresentableWindowUtcOffset_ReturnsNull()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("West", TimeSpan.FromHours(-3), "West", "West");
        var instantAtUtc = new DateTime(9999, 12, 31, 22, 0, 0, DateTimeKind.Utc);
        RepeatReminderClock.MoveIntoWindow(instantAtUtc, new(15, new(23, 0), new(23, 30)), zone)
            .Should().BeNull();
    }

    [Fact]
    public void LatestDue_LastRepresentableCandidateStopsWithoutOverflow()
    {
        var firstAtUtc = new DateTime(9999, 12, 31, 22, 0, 0, DateTimeKind.Utc);
        var nowAtUtc = new DateTime(9999, 12, 31, 23, 50, 0, DateTimeKind.Utc);
        RepeatReminderClock.LatestDue(firstAtUtc, nowAtUtc, new(15, new(22, 0), new(23, 59)), TimeZoneInfo.Utc)
            .Should().Be(new DateTime(9999, 12, 31, 23, 45, 0, DateTimeKind.Utc));
    }

    [Theory]
    [InlineData("UTC", 15, 8, 22, 2027, 1, "2027-01-01T12:45:00Z", "2027-04-01T12:30:00Z")]
    [InlineData("UTC", 420, 22, 6, 2027, 1, "2027-01-01T22:00:00Z", "2027-04-01T05:00:00Z")]
    [InlineData("UTC", 1380, 0, 23, 2027, 1, "2027-01-02T11:30:00Z", "2027-03-31T15:30:00Z")]
    [InlineData("America/New_York", 30, 22, 6, 2027, 1, "2027-01-02T03:00:00Z", "2027-04-01T10:30:00Z")]
    [InlineData("America/New_York", 1380, 0, 23, 2027, 1, "2027-01-02T11:30:00Z", "2027-03-31T15:30:00Z")]
    [InlineData("America/New_York", 15, 1, 2, 2027, 9, "2027-09-02T05:00:00Z", "2027-11-30T07:45:00Z")]
    [InlineData("America/New_York", 1380, 0, 23, 2050, 9, "2050-09-02T11:30:00Z", "2050-11-29T15:30:00Z")]
    [InlineData("America/New_York", 420, 22, 6, 2050, 1, "2050-01-02T03:00:00Z", "2050-04-01T09:00:00Z")]
    [InlineData("Australia/Lord_Howe", 30, 1, 3, 2027, 8, "2027-08-01T14:30:00Z", "2027-10-29T16:30:00Z")]
    public void NinetyDayAnchor_MatchesTheStepWalk(string zoneId, int minutes, int startHour, int endHour, int year, int month,
        string first, string expectedLatest)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(zoneId);
        var anchorAtUtc = new DateTime(year, month, 1, 12, 30, 0, DateTimeKind.Utc);
        var options = new RepeatReminderOptions(minutes, new(startHour, 0), new(endHour, 59));
        var firstAtUtc = DateTime.Parse(first, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal);
        var nowAtUtc = anchorAtUtc.AddDays(90);

        RepeatReminderClock.Next(anchorAtUtc, options, zone).Should().Be(firstAtUtc);
        RepeatReminderClock.LatestDue(firstAtUtc, nowAtUtc, options, zone)
            .Should().Be(DateTime.Parse(expectedLatest, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal));
    }

    [Fact]
    public async Task ActiveWindow_CalculationIsBoundedForAnAncientAnchor()
    {
        var firstAtUtc = new DateTime(1, 1, 1, 8, 0, 0, DateTimeKind.Utc);
        var nowAtUtc = new DateTime(9990, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var options = new RepeatReminderOptions(15, new(8, 0), new(22, 0));

        var dueAtUtc = await Task.Run(() => RepeatReminderClock.LatestDue(firstAtUtc, nowAtUtc, options, TimeZoneInfo.Utc))
            .WaitAsync(TimeSpan.FromSeconds(2));

        dueAtUtc.Should().Be(nowAtUtc);
    }

    [Fact]
    public void OldAnchor_PreservesTheIntervalPhaseInsideAnActiveWindow()
    {
        var anchorAtUtc = new DateTime(2027, 9, 1, 12, 30, 0, DateTimeKind.Utc);
        var options = new RepeatReminderOptions(1380, new(0, 0), new(23, 59));
        var firstAtUtc = new DateTime(2027, 9, 2, 11, 30, 0, DateTimeKind.Utc);
        var nowAtUtc = anchorAtUtc.AddDays(8);

        RepeatReminderClock.Next(anchorAtUtc, options, TimeZoneInfo.Utc).Should().Be(firstAtUtc);
        RepeatReminderClock.LatestDue(firstAtUtc, nowAtUtc, options, TimeZoneInfo.Utc)
            .Should().Be(new DateTime(2027, 9, 9, 4, 30, 0, DateTimeKind.Utc));
    }

    [Fact]
    public void AmbiguousActiveWindow_DoesNotMoveNextReminderBeforeTheDose()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var doseAtUtc = new DateTime(2027, 11, 7, 6, 0, 0, DateTimeKind.Utc);
        RepeatReminderClock.Next(doseAtUtc, new RepeatReminderOptions(15, new(1, 30), new(1, 45)), zone)
            .Should().Be(new DateTime(2027, 11, 7, 6, 30, 0, DateTimeKind.Utc));
    }

    [Fact]
    public void SpringForward_MovesAnInvalidWindowStartToTheFirstValidInstant()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var anchorAtUtc = new DateTime(2027, 3, 14, 5, 15, 0, DateTimeKind.Utc);
        RepeatReminderClock.Next(anchorAtUtc, new RepeatReminderOptions(60, new(2, 30), new(4, 0)), zone)
            .Should().Be(new DateTime(2027, 3, 14, 7, 0, 0, DateTimeKind.Utc));
    }
}
