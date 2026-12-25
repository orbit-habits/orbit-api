using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Orbit.Application.Gamification.Services;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Tests.Persistence;

public class TimeOfDayAchievementCountsTests
{
    [Theory]
    [InlineData("America/New_York", 1, 1)]
    [InlineData("Asia/Kolkata", 1, 0)]
    public async Task SqlMinuteGroups_PreserveDaylightSavingAndHalfHourBandEdges(string zoneId, int early, int night)
    {
        using var factory = new SqliteOrbitDbContextFactory();
        var db = factory.Context;
        var user = User.Create("Bands", "bands@example.test").Value;
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, user.Id, "Read",
            FrequencyUnit.Day, 1, new DateOnly(2026, 10, 1))).Value;
        db.Users.Add(user);
        db.Habits.Add(habit);
        DateTime[] instants = [new(2026, 10, 31, 11, 30, 0, DateTimeKind.Utc),
            new(2026, 11, 1, 11, 30, 0, DateTimeKind.Utc),
            new(2026, 11, 1, 2, 30, 0, DateTimeKind.Utc),
            new(2026, 11, 2, 2, 30, 0, DateTimeKind.Utc),
            new(2026, 11, 2, 1, 15, 0, DateTimeKind.Utc),
            new(2026, 11, 2, 1, 45, 0, DateTimeKind.Utc)];
        db.HabitLogs.AddRange(instants.Select((instant, index) => HabitLog.FromScheduleRead(Guid.NewGuid(),
            habit.Id, DateOnly.FromDateTime(instant), 1, index, instant)));
        await db.SaveChangesAsync();
        var counts = await TimeOfDayAchievementCounts.ReadAsync(new GenericRepository<HabitLog>(db), [habit.Id],
            new HashSet<string>(), TimeZoneInfo.FindSystemTimeZoneById(zoneId), default, new Clock());
        counts.Should().Be(new TimeOfDayCounts(early, night));
    }

    [Fact]
    public async Task SkippedRows_WithZeroValue_DoNotCountTowardEarlyOrNight()
    {
        using var factory = new SqliteOrbitDbContextFactory();
        var db = factory.Context;
        var user = User.Create("Skipper", "skipper-bands@example.test").Value;
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Flexible, user.Id, "Read",
            FrequencyUnit.Week, 3, new DateOnly(2026, 10, 1))).Value;
        db.Users.Add(user);
        db.Habits.Add(habit);
        DateTime[] instants = [new(2026, 11, 1, 5, 30, 0, DateTimeKind.Utc),
            new(2026, 11, 1, 23, 30, 0, DateTimeKind.Utc),
            new(2026, 11, 2, 5, 30, 0, DateTimeKind.Utc),
            new(2026, 11, 2, 23, 30, 0, DateTimeKind.Utc)];
        db.HabitLogs.AddRange(instants.Select((instant, index) => HabitLog.FromScheduleRead(Guid.NewGuid(),
            habit.Id, DateOnly.FromDateTime(instant), index < 2 ? 0 : 1, index, instant)));
        await db.SaveChangesAsync();
        var counts = await TimeOfDayAchievementCounts.ReadAsync(new GenericRepository<HabitLog>(db), [habit.Id],
            new HashSet<string>(), TimeZoneInfo.Utc, default, new Clock());
        counts.Should().Be(new TimeOfDayCounts(1, 1));
    }

    [Fact]
    public async Task OlderHistory_IsBoundedByTheIndexedUpdateTime_AndALaterEditChangesNoCount()
    {
        var counter = new CountingDbCommandInterceptor();
        using var factory = new SqliteOrbitDbContextFactory(counter);
        var db = factory.Context;
        var user = User.Create("Edits", "edited-bands@example.test").Value;
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, user.Id, "Read",
            FrequencyUnit.Day, 1, new DateOnly(2026, 7, 1))).Value;
        db.Users.Add(user);
        db.Habits.Add(habit);
        await db.SaveChangesAsync();
        var windowStart = new Clock().GetUtcNow().UtcDateTime.AddDays(-90);
        (DateTime Created, DateTime Updated)[] rows =
        [
            (windowStart.AddHours(5), windowStart.AddHours(5)),
            (windowStart.AddHours(5).AddDays(1), windowStart.AddDays(80)),
            (windowStart.AddHours(5).AddDays(-1), windowStart.AddDays(80)),
            (windowStart.AddHours(5).AddDays(-30), windowStart.AddHours(5).AddDays(-30))
        ];
        foreach (var (row, index) in rows.Select((row, index) => (row, index)))
        {
            var log = HabitLog.FromScheduleRead(Guid.NewGuid(), habit.Id, DateOnly.FromDateTime(row.Created), 1, index, row.Created);
            db.HabitLogs.Add(log);
            await db.SaveChangesAsync();
            await db.HabitLogs.Where(item => item.Id == log.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.UpdatedAtUtc, row.Updated));
        }
        counter.Reset();

        var counts = await TimeOfDayAchievementCounts.ReadAsync(new GenericRepository<HabitLog>(db), [habit.Id],
            new HashSet<string>(), TimeZoneInfo.Utc, default, new Clock());

        counts.Should().Be(new TimeOfDayCounts(2, 0));
        counter.Commands.Should().ContainSingle().Which.Sql.Should().Contain("\"UpdatedAtUtc\" >=");
    }

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 11, 3, 0, 0, 0, TimeSpan.Zero);
    }
}
