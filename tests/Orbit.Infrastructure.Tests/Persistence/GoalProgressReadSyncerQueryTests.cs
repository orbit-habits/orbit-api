using FluentAssertions;
using NSubstitute;
using Orbit.Application.Goals.Services;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Tests.Persistence;

/// <summary>A standard goal takes its value from a count in SQL. Only a streak goal reads the logs of its habits.</summary>
public class GoalProgressReadSyncerQueryTests
{
    private const int StandardLogs = 40;
    private const int StreakLogs = 5;
    private static readonly DateOnly Today = new(2026, 6, 15);

    private readonly CountingDbCommandInterceptor _counter = new();

    [Fact]
    public async Task FreshValues_StandardGoalsOnly_ReadNoLogRows()
    {
        using var factory = new SqliteOrbitDbContextFactory(_counter);
        var (user, goals) = await SeedAsync(factory.Context, withStreakGoal: false);

        var values = await ReadAsync(factory.Context, user);

        values.Should().BeEquivalentTo(new Dictionary<Guid, int>
        {
            [goals["standard"]] = StandardLogs,
            [goals["standard with a new habit"]] = 0
        });
        _counter.CommandCount.Should().Be(2);
        LogRows().Should().Be(0);
    }

    [Fact]
    public async Task FreshValues_WithAStreakGoal_ReadOnlyTheLogsOfItsHabits()
    {
        using var factory = new SqliteOrbitDbContextFactory(_counter);
        var (user, goals) = await SeedAsync(factory.Context, withStreakGoal: true);

        var values = await ReadAsync(factory.Context, user);

        values.Should().BeEquivalentTo(new Dictionary<Guid, int>
        {
            [goals["standard"]] = StandardLogs,
            [goals["standard with a new habit"]] = 0,
            [goals["streak"]] = StreakLogs,
            [goals["streak with no habit"]] = 0
        });
        _counter.CommandCount.Should().Be(5);
        LogRows().Should().Be(StreakLogs);
        _counter.Commands.Should().OnlyContain(command => !command.Sql.Contains("\"HabitLogs\"", StringComparison.Ordinal)
            || !command.Sql.Contains("\"Note\"", StringComparison.Ordinal));
    }

    private int LogRows() => _counter.Commands
        .Where(command => command.Sql.Contains("\"HabitLogs\"", StringComparison.Ordinal)
            && !command.Sql.Contains("COUNT(", StringComparison.Ordinal))
        .Sum(command => command.Rows);

    private static async Task<IReadOnlyDictionary<Guid, int>> ReadAsync(OrbitDbContext db, User user)
    {
        var dates = Substitute.For<IUserDateService>();
        dates.GetUserWeekStartDayAsync(user.Id, Arg.Any<CancellationToken>()).Returns(1);
        return await new GoalProgressReadSyncer(new GenericRepository<Goal>(db), dates)
            .ComputeFreshValuesAsync(user.Id, Today, CancellationToken.None);
    }

    private async Task<(User User, Dictionary<string, Guid> Goals)> SeedAsync(OrbitDbContext db, bool withStreakGoal)
    {
        var user = User.Create("Goals", "goal-values@example.test").Value;
        var standard = NewGoal(user.Id, "standard", GoalType.Standard);
        var unused = NewGoal(user.Id, "standard with a new habit", GoalType.Standard);
        var unlinked = NewGoal(user.Id, "standard with no habit", GoalType.Standard);
        var formerlyLinked = NewGoal(user.Id, "standard with a deleted habit", GoalType.Standard);
        var goals = new List<Goal> { standard, unused, unlinked, formerlyLinked };
        var deletedHabit = NewHabit(user.Id, 3);
        deletedHabit.SoftDelete();
        Link(standard, NewHabit(user.Id, StandardLogs));
        Link(unused, NewHabit(user.Id, 0));
        Link(formerlyLinked, deletedHabit);
        if (withStreakGoal)
        {
            var streak = NewGoal(user.Id, "streak", GoalType.Streak);
            Link(streak, NewHabit(user.Id, StreakLogs));
            goals.AddRange([streak, NewGoal(user.Id, "streak with no habit", GoalType.Streak)]);
        }

        db.Users.Add(user);
        db.Goals.AddRange(goals);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        _counter.Reset();
        return (user, goals.ToDictionary(goal => goal.Title, goal => goal.Id));
    }

    private static void Link(Goal goal, Habit habit) => goal.AddHabit(habit);

    private static Goal NewGoal(Guid userId, string title, GoalType type) =>
        Goal.Create(new Goal.CreateGoalParams(userId, title, 100, "times", Type: type)).Value;

    private static Habit NewHabit(Guid userId, int logs)
    {
        var start = Today.AddDays(1 - Math.Max(1, logs));
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, userId, "Habit", FrequencyUnit.Day, 1,
            start, CreatedAtUtc: start.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc))).Value;
        for (var day = 0; day < logs; day++)
            habit.Log(start.AddDays(day)).IsSuccess.Should().BeTrue();
        return habit;
    }
}
