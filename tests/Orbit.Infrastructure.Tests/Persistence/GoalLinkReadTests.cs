using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Orbit.Application.Goals.Commands;
using Orbit.Application.Goals.Services;
using Orbit.Application.Habits.Commands;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Tests.Persistence;

/// <summary>A link between habits and goals changes no log, and the goal sync reads its own. So the link itself loads no log.</summary>
public class GoalLinkReadTests
{
    private static readonly DateOnly Today = new(2026, 6, 1);

    [Theory]
    [InlineData("goals-to-habit")]
    [InlineData("bulk-goals-to-habits")]
    [InlineData("habits-to-goal")]
    [InlineData("create-goal")]
    public async Task Link_LoadsNoLogAndSavesTheLink(string operation)
    {
        var counter = new CountingDbCommandInterceptor();
        using var factory = new SqliteOrbitDbContextFactory(counter);
        var db = factory.Context;
        var user = User.Create("Links", "goal-links@example.test").Value;
        db.Users.Add(user);
        var habits = Enumerable.Range(0, 3).Select(index => Habit.Create(new HabitCreateParams(
            HabitSchedule.Recurring, user.Id, $"Habit {index}", FrequencyUnit.Day, 1, Today.AddDays(-10))).Value).ToArray();
        foreach (var habit in habits)
            for (var day = 0; day < 10; day++)
                habit.Log(Today.AddDays(-day), advanceDueDate: false).IsSuccess.Should().BeTrue();
        var goal = Goal.Create(user.Id, "Goal", 10, "times").Value;
        goal.AddHabit(habits[1]);
        db.Habits.AddRange(habits);
        db.Goals.Add(goal);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var habitRepository = new GenericRepository<Habit>(db);
        var goalRepository = new GenericRepository<Goal>(db);
        var unit = new UnitOfWork(db, new DatabaseConnectionSettings());
        var dates = Substitute.For<IUserDateService>();
        dates.GetUserTodayAsync(user.Id, Arg.Any<CancellationToken>()).Returns(Today);
        var completion = Substitute.For<IGoalCompletionService>();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        counter.Reset();

        var linked = operation switch
        {
            "goals-to-habit" => (await new LinkGoalsToHabitCommandHandler(habitRepository, goalRepository, completion, dates)
                .Handle(new(user.Id, habits[0].Id, [goal.Id]), default)).IsSuccess,
            "bulk-goals-to-habits" => (await new BulkLinkGoalsToHabitsCommandHandler(habitRepository, goalRepository, completion, dates)
                .Handle(new(user.Id, [new BulkLinkGoalsItem(habits[0].Id, [goal.Id])]), default)).IsSuccess,
            "habits-to-goal" => (await new LinkHabitsToGoalCommandHandler(goalRepository, habitRepository, completion, dates, cache)
                .Handle(new(user.Id, goal.Id, [habits[0].Id]), default)).IsSuccess,
            _ => (await new CreateGoalCommandHandler(goalRepository, habitRepository, dates,
                    Substitute.For<IGamificationService>(), completion, unit, cache, NullLogger<CreateGoalCommandHandler>.Instance)
                .Handle(new(user.Id, "New", null, 5, "times", null, HabitIds: [habits[0].Id]), default)).IsSuccess
        };

        linked.Should().BeTrue();
        counter.Commands.Should().OnlyContain(command => !command.Sql.Contains("\"HabitLogs\"", StringComparison.Ordinal));
        await unit.SaveChangesAsync();
        db.ChangeTracker.Clear();
        (await db.Habits.AsNoTracking().Include(habit => habit.Goals).SingleAsync(habit => habit.Id == habits[0].Id))
            .Goals.Should().ContainSingle();
        (await db.HabitLogs.CountAsync()).Should().Be(30);
    }
}
