using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Orbit.Application.Common;
using Orbit.Application.Goals.Services;
using Orbit.Application.Habits.Commands;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Tests.Persistence;

/// <summary>The cost of a change of one habit must stay the same when the account has more habits beside it.</summary>
public class HabitBranchReadTests
{
    private static readonly DateOnly Today = new(2026, 6, 15);

    [Theory]
    [InlineData("create")]
    [InlineData("create many")]
    [InlineData("create sub")]
    [InlineData("create many under a parent")]
    [InlineData("move")]
    [InlineData("duplicate")]
    [InlineData("duplicate many")]
    [InlineData("delete")]
    [InlineData("delete many")]
    public async Task Change_ReadsTheSameRowsForASmallAndALargeAccount(string change)
    {
        var small = await RunAsync(change, others: 3);
        var large = await RunAsync(change, others: 90);

        large.Should().Be(small);
    }

    private static async Task<(int Statements, int Rows)> RunAsync(string change, int others)
    {
        var counter = new CountingDbCommandInterceptor();
        using var factory = new SqliteOrbitDbContextFactory(counter);
        var db = factory.Context;
        var user = User.Create("Branch", "branch@example.test").Value;
        db.Users.Add(user);
        Habit Make(string title, Guid? parentId, int position) => Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, user.Id,
            title, FrequencyUnit.Day, 1, Today, ParentHabitId: parentId, Position: position)).Value;
        var root = Make("Root", null, 0);
        var middle = Make("Middle", root.Id, 0);
        var leaf = Make("Leaf", middle.Id, 4);
        var otherHabits = Enumerable.Range(1, others).Select(index => Make("Other " + index, null, index)).ToList();
        db.Habits.AddRange([root, middle, leaf, .. otherHabits]);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        counter.Reset();

        var habits = new GenericRepository<Habit>(db);
        var logs = new GenericRepository<HabitLog>(db);
        var tags = new GenericRepository<Tag>(db);
        var goals = new GenericRepository<Goal>(db);
        var unit = new UnitOfWork(db, new DatabaseConnectionSettings());
        var dates = Substitute.For<IUserDateService>();
        dates.GetUserTodayAsync(user.Id, Arg.Any<CancellationToken>()).Returns(Today);
        var gate = Substitute.For<IPayGateService>();
        gate.CanCreateHabits(user.Id, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(Result.Success());
        var config = Substitute.For<IAppConfigService>();
        config.GetAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(call => call.ArgAt<int>(1));
        var streaks = Substitute.For<IUserStreakService>();
        var gamification = Substitute.For<IGamificationService>();
        var completion = Substitute.For<IGoalCompletionService>();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var createMany = new BulkCreateHabitsCommandHandler(new(habits, new GenericRepository<GoogleCalendarSyncSuggestion>(db), tags, goals),
            gate, dates, unit, cache, config, completion, gamification, NullLogger<BulkCreateHabitsCommandHandler>.Instance);

        Result result = change switch
        {
            "create" => await new CreateHabitCommandHandler(new(habits, tags, goals), dates, gate, gamification, completion, unit, cache,
                NullLogger<CreateHabitCommandHandler>.Instance).Handle(new(user.Id, "New", null, FrequencyUnit.Day, 1), default),
            "create many" => await createMany.Handle(new(user.Id, [new("New", null, FrequencyUnit.Day, 1)]), default),
            "create many under a parent" => await createMany.Handle(
                new(user.Id, [new("New", null, FrequencyUnit.Day, 1, ParentHabitId: middle.Id)]), default),
            "create sub" => await new CreateSubHabitCommandHandler(habits, tags, dates, unit, config, gate, cache)
                .Handle(new(user.Id, middle.Id, "New", null), default),
            "move" => await new MoveHabitParentCommandHandler(habits, unit, config, gate)
                .Handle(new(user.Id, otherHabits[0].Id, middle.Id), default),
            "duplicate" => await new DuplicateHabitCommandHandler(habits, logs, gate, unit, dates, Substitute.For<IGoalCompletionService>(), cache).Handle(new(user.Id, root.Id), default),
            "duplicate many" => await new BulkDuplicateHabitsCommandHandler(habits, logs, gate, unit, dates, Substitute.For<IGoalCompletionService>(), cache)
                .Handle(new(user.Id, [new(root.Id), new(leaf.Id)]), default),
            "delete" => await new DeleteHabitCommandHandler(habits, streaks, unit, dates, cache).Handle(new(user.Id, root.Id), default),
            _ => await new BulkDeleteHabitsCommandHandler(habits, streaks, unit, dates, cache).Handle(new(user.Id, [root.Id]), default)
        };

        result.IsSuccess.Should().BeTrue(result.Error);
        var cost = (counter.CommandCount, counter.Commands.Sum(command => command.Rows));
        db.ChangeTracker.Clear();
        await AssertOutcomeAsync(change, db, (root.Id, middle.Id, leaf.Id, otherHabits[0].Id), others);
        return cost;
    }

    private static async Task AssertOutcomeAsync(
        string change, OrbitDbContext db, (Guid Root, Guid Middle, Guid Leaf, Guid Other) ids, int others)
    {
        var live = await db.Habits.AsNoTracking().ToListAsync();
        switch (change)
        {
            case "create" or "create many":
                live.Single(habit => habit.Title == "New").Position.Should().Be(others + 1);
                break;
            case "create sub" or "create many under a parent":
                live.Single(habit => habit.Title == "New").Should().Match<Habit>(habit => habit.Position == 5 && habit.ParentHabitId == ids.Middle);
                break;
            case "move":
                live.Single(habit => habit.Id == ids.Other).ParentHabitId.Should().Be(ids.Middle);
                break;
            case "duplicate" or "duplicate many":
                var copy = live.Single(habit => habit.Title == "Root" && habit.Id != ids.Root);
                copy.Position.Should().Be(others + 1);
                var middleCopy = live.Single(habit => habit.Title == "Middle" && habit.ParentHabitId == copy.Id);
                live.Should().ContainSingle(habit => habit.Title == "Leaf" && habit.ParentHabitId == middleCopy.Id);
                live.Count(habit => habit.Title == "Leaf" && habit.ParentHabitId == ids.Middle && habit.Id != ids.Leaf && habit.Position == 5)
                    .Should().Be(change == "duplicate many" ? 1 : 0);
                break;
            default:
                live.Should().HaveCount(others).And.OnlyContain(habit => habit.Title.StartsWith("Other"));
                break;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Duplicate_StoresTheGoalLinksOfTheCopyAndLeavesADeletedGoalOut(bool many)
    {
        using var factory = new SqliteOrbitDbContextFactory();
        var db = factory.Context;
        var user = User.Create("Copy", "copy-goals@example.test").Value;
        db.Users.Add(user);
        var root = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, user.Id, "Run", FrequencyUnit.Day, 1, Today)).Value;
        var tag = Tag.Create(user.Id, "Sport", "#112233").Value;
        var live = Goal.Create(new Goal.CreateGoalParams(user.Id, "Health", 10, "days")).Value;
        var deleted = Goal.Create(new Goal.CreateGoalParams(user.Id, "Old", 10, "days")).Value;
        root.AddTag(tag);
        root.AddGoal(live);
        root.AddGoal(deleted);
        db.AddRange(root, tag, live, deleted);
        await db.SaveChangesAsync();
        deleted.SoftDelete();
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var unit = new UnitOfWork(db, new DatabaseConnectionSettings());
        var dates = Substitute.For<IUserDateService>();
        dates.GetUserTodayAsync(user.Id, Arg.Any<CancellationToken>()).Returns(Today);
        dates.GetUserWeekStartDayAsync(user.Id, Arg.Any<CancellationToken>()).Returns(1);
        var gate = Substitute.For<IPayGateService>();
        gate.CanCreateHabits(user.Id, 1, Arg.Any<CancellationToken>()).Returns(Result.Success());
        var habits = new GenericRepository<Habit>(db);
        var logs = new GenericRepository<HabitLog>(db);
        var completion = new GoalCompletionService(new GenericRepository<Goal>(db), Substitute.For<IGamificationService>(), unit, dates);
        using var cache = new MemoryCache(new MemoryCacheOptions());

        Result result = many
            ? await new BulkDuplicateHabitsCommandHandler(habits, logs, gate, unit, dates, completion, cache).Handle(new(user.Id, [new(root.Id)]), default)
            : await new DuplicateHabitCommandHandler(habits, logs, gate, unit, dates, completion, cache).Handle(new(user.Id, root.Id), default);

        result.IsSuccess.Should().BeTrue(result.Error);
        db.ChangeTracker.Clear();
        var copy = await db.Habits.AsNoTracking().Include(habit => habit.Goals).Include(habit => habit.Tags).SingleAsync(habit => habit.Id != root.Id);
        copy.Goals.Should().ContainSingle().Which.Id.Should().Be(live.Id);
        copy.Tags.Should().ContainSingle().Which.Id.Should().Be(tag.Id);
        (await db.Goals.AsNoTracking().Include(goal => goal.Habits).SingleAsync(goal => goal.Id == live.Id)).Habits.Should().HaveCount(2);
    }

    [Fact]
    public async Task Move_StillRefusesACircleAndATreeThatIsTooDeep()
    {
        using var factory = new SqliteOrbitDbContextFactory();
        var db = factory.Context;
        var user = User.Create("Branch", "branch-rules@example.test").Value;
        db.Users.Add(user);
        var chain = new List<Habit>();
        for (var level = 0; level < 4; level++)
            chain.Add(Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, user.Id, "Level " + level, FrequencyUnit.Day, 1, Today,
                ParentHabitId: level == 0 ? null : chain[level - 1].Id)).Value);
        var pair = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, user.Id, "Pair", FrequencyUnit.Day, 1, Today)).Value;
        var pairChild = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, user.Id, "Pair child", FrequencyUnit.Day, 1, Today,
            ParentHabitId: pair.Id)).Value;
        db.Habits.AddRange([.. chain, pair, pairChild]);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var config = Substitute.For<IAppConfigService>();
        config.GetAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(call => call.ArgAt<int>(1));
        var handler = new MoveHabitParentCommandHandler(new GenericRepository<Habit>(db), new UnitOfWork(db, new DatabaseConnectionSettings()),
            config, Substitute.For<IPayGateService>());

        (await handler.Handle(new(user.Id, chain[0].Id, chain[3].Id), default)).ErrorCode.Should().Be(ErrorMessages.CircularReference.Code);
        (await handler.Handle(new(user.Id, pair.Id, chain[3].Id), default)).ErrorCode.Should().Be(ErrorMessages.MaxDepthReached.Code);
        (await handler.Handle(new(user.Id, pair.Id, chain[2].Id), default)).IsSuccess.Should().BeTrue();
    }
}
