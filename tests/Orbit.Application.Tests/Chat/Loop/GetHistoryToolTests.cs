using System.Linq.Expressions;
using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat.Loop;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Tests.Chat.Loop;

/// <summary>Today is Wednesday 2026-10-14.</summary>
public class GetHistoryToolTests
{
    private static async Task<HistoryRead> Read(Habit habit, string from, string to, params string[] groups)
    {
        var habits = Substitute.For<IGenericRepository<Habit>>();
        habits.FindAsync(Arg.Any<Expression<Func<Habit, bool>>>(), Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(), Arg.Any<CancellationToken>())
            .Returns([habit]);
        var users = Substitute.For<IGenericRepository<User>>();
        users.GetByIdAsync(LoopAccount.Person, Arg.Any<CancellationToken>()).Returns(User.Create("Ana", "ana@example.com").Value);
        var dates = Substitute.For<IUserDateService>();
        dates.GetUserTodayAsync(LoopAccount.Person, Arg.Any<CancellationToken>()).Returns(LoopAccount.Today);

        var result = await new GetHistoryTool(habits, users, dates).ExecuteAsync(
            JsonSerializer.SerializeToElement(new { from, to, group_by = groups }), LoopAccount.Person, default);

        result.Success.Should().BeTrue(result.Error);
        return result.Payload.Should().BeOfType<HistoryRead>().Subject;
    }

    [Fact]
    public async Task APeriodThatGoesPastToday_CountsThePlanUpToToday()
    {
        var habit = LoopAccount.Daily("Read").DoneOn(new(2026, 10, 12), new(2026, 10, 13));

        var month = await Read(habit, "2026-10-12", "2026-10-31", "habit");

        month.Total.Should().Be("2 of 3 (67%)", "the days after today are no miss");
        month.Rows.Should().ContainSingle().Which.Should().EndWith("2 of 3 (67%)");
        month.Counts.Should().Contain("after today");
    }

    [Fact]
    public async Task APeriodThatIsOver_CountsItsWholePlan()
    {
        var week = await Read(LoopAccount.Daily("Read").DoneOn(new DateOnly(2026, 10, 5)), "2026-10-05", "2026-10-11", "habit");

        week.Total.Should().Be("1 of 7 (14%)");
        week.Counts.Should().NotContain("today");
    }

    [Fact]
    public async Task APeriodThatDidNotStart_ShowsThePlanAndSaysThatNothingIsAMiss()
    {
        var week = await Read(LoopAccount.Daily("Read"), "2026-10-19", "2026-10-25", "habit");

        week.Total.Should().Be("7 planned");
        week.Rows.Should().ContainSingle().Which.Should().EndWith(": 7 planned");
        week.Counts.Should().Contain("did not start");
    }

    [Theory]
    [InlineData("hour")]
    [InlineData("hour", "habit")]
    [InlineData("habit", "hour")]
    public async Task AnHour_HasOnlyANumberOfRecords(params string[] groups)
    {
        var habit = LoopAccount.Daily("Read").DoneOn(new(2026, 10, 12), new(2026, 10, 13));
        foreach (var log in habit.Logs)
            typeof(HabitLog).GetProperty(nameof(HabitLog.CreatedAtUtc))!.SetValue(log, log.Date.ToDateTime(new(7, 20), DateTimeKind.Utc));

        var hours = await Read(habit, "2026-10-08", "2026-10-13", groups);

        hours.Rows.Should().ContainSingle().Which.Should().EndWith(": 2", "an hour has no plan, so it has no percentage").And.Contain("07:00");
    }
}
