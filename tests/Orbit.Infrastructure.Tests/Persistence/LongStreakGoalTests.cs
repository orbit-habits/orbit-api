using FluentAssertions;
using NSubstitute;
using Orbit.Application.Goals.Services;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Tests.Persistence;

public sealed class LongStreakGoalTests : IDisposable
{
    private static readonly DateOnly Today = new(2026, 7, 31);
    private readonly SqliteOrbitDbContextFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task ComputeFreshValues_StreakOverOneYear_IsNotCutAtThreeHundredSixtySixDays()
    {
        var user = User.Create("Long Streak", "long-streak@example.com").Value;
        var start = Today.AddDays(-399);
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, user.Id, "Read", FrequencyUnit.Day, 1, start)).Value;
        typeof(Habit).GetProperty(nameof(Habit.CreatedAtUtc))!.SetValue(habit, start.ToDateTime(new TimeOnly(12, 0), DateTimeKind.Utc));
        for (var day = start; day <= Today; day = day.AddDays(1))
            habit.Log(day, advanceDueDate: false).IsSuccess.Should().BeTrue();
        var goal = Goal.Create(new Goal.CreateGoalParams(user.Id, "Read each day", 500, "days", Type: GoalType.Streak)).Value;
        habit.AddGoal(goal);
        _factory.Context.Users.Add(user);
        _factory.Context.Habits.Add(habit);
        _factory.Context.Goals.Add(goal);
        await _factory.Context.SaveChangesAsync();
        _factory.Context.ChangeTracker.Clear();
        var dates = Substitute.For<IUserDateService>();
        dates.GetUserWeekStartDayAsync(user.Id, Arg.Any<CancellationToken>()).Returns(1);

        var fresh = await new GoalProgressReadSyncer(new GenericRepository<Goal>(_factory.Context), dates)
            .ComputeFreshValuesAsync(user.Id, Today, CancellationToken.None);

        fresh[goal.Id].Should().Be(400);
    }
}
