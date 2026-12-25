using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;
using Orbit.Application.Common;
using Orbit.Application.Goals.Services;
using Orbit.Application.Habits.Commands;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Tests.Persistence;

public class DeleteThenRestoreGoalLinksTests
{
    private static readonly DateOnly Today = new(2026, 12, 24);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeleteThenRestore_GivesTheGoalLinksBack(bool bulk)
    {
        using var factory = new SqliteOrbitDbContextFactory();
        var context = factory.Context;
        var user = User.Create("Undo User", "undo-links@example.com").Value;
        var parent = NewHabit(user.Id, null);
        var child = NewHabit(user.Id, parent.Id);
        var goal = Goal.Create(user.Id, "Run", 10m, "sessions").Value;
        var childGoal = Goal.Create(user.Id, "Walk", 10m, "sessions").Value;
        parent.AddGoal(goal);
        child.AddGoal(childGoal);
        context.AddRange(user, parent, child, goal, childGoal);
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        var work = Work(context);
        var streaks = Substitute.For<IUserStreakService>();
        var goals = Substitute.For<IGoalCompletionService>();
        var gate = Substitute.For<IPayGateService>();
        gate.CanCreateHabits(user.Id, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(Result.Success());
        var dates = Substitute.For<IUserDateService>();
        dates.GetUserTodayAsync(user.Id, Arg.Any<CancellationToken>()).Returns(Today);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var habits = new GenericRepository<Habit>(context);

        if (bulk)
            (await new BulkDeleteHabitsCommandHandler(habits, streaks, work, dates, cache)
                .Handle(new BulkDeleteHabitsCommand(user.Id, [parent.Id]), default)).IsSuccess.Should().BeTrue();
        else
            (await new DeleteHabitCommandHandler(habits, streaks, work, dates, cache)
                .Handle(new DeleteHabitCommand(user.Id, parent.Id), default)).IsSuccess.Should().BeTrue();
        context.ChangeTracker.Clear();
        (await context.Goals.AsNoTracking().Include(g => g.Habits).ToListAsync())
            .Should().OnlyContain(g => g.Habits.Count == 0 && !g.IsProgressDerived);

        if (bulk)
            (await new BulkRestoreHabitsCommandHandler(habits, gate, streaks, goals, work, dates, cache)
                .Handle(new BulkRestoreHabitsCommand(user.Id, [parent.Id]), default)).IsSuccess.Should().BeTrue();
        else
            (await new RestoreHabitCommandHandler(habits, gate, streaks, goals, work, dates, cache)
                .Handle(new RestoreHabitCommand(user.Id, parent.Id), default)).IsSuccess.Should().BeTrue();
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        var restored = await context.Habits.AsNoTracking().Include(h => h.Goals).ToListAsync();
        restored.Single(h => h.Id == parent.Id).Goals.Select(g => g.Id).Should().Equal(goal.Id);
        restored.Single(h => h.Id == child.Id).Goals.Select(g => g.Id).Should().Equal(childGoal.Id);
        await goals.Received(1).SyncDerivedGoalsAsync(user.Id,
            Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Count == 2 && ids.Contains(goal.Id) && ids.Contains(childGoal.Id)),
            Today, false, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeleteThenRestore_GoalWithAnotherLiveHabit_CountsBothAgain(bool bulk)
    {
        using var factory = new SqliteOrbitDbContextFactory();
        var context = factory.Context;
        var user = User.Create("Undo User", "undo-shared@example.com").Value;
        var parent = NewHabit(user.Id, null);
        var other = NewHabit(user.Id, null);
        var goal = Goal.Create(user.Id, "Run", 10m, "sessions").Value;
        parent.AddGoal(goal);
        other.AddGoal(goal);
        goal.SyncStandardProgress(3).IsSuccess.Should().BeTrue();
        context.AddRange(user, parent, other, goal);
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        var work = Work(context);
        var streaks = Substitute.For<IUserStreakService>();
        var goals = Substitute.For<IGoalCompletionService>();
        var gate = Substitute.For<IPayGateService>();
        gate.CanCreateHabits(user.Id, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(Result.Success());
        var dates = Substitute.For<IUserDateService>();
        dates.GetUserTodayAsync(user.Id, Arg.Any<CancellationToken>()).Returns(Today);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var habits = new GenericRepository<Habit>(context);

        if (bulk)
            (await new BulkDeleteHabitsCommandHandler(habits, streaks, work, dates, cache)
                .Handle(new BulkDeleteHabitsCommand(user.Id, [parent.Id]), default)).IsSuccess.Should().BeTrue();
        else
            (await new DeleteHabitCommandHandler(habits, streaks, work, dates, cache)
                .Handle(new DeleteHabitCommand(user.Id, parent.Id), default)).IsSuccess.Should().BeTrue();
        context.ChangeTracker.Clear();

        if (bulk)
            (await new BulkRestoreHabitsCommandHandler(habits, gate, streaks, goals, work, dates, cache)
                .Handle(new BulkRestoreHabitsCommand(user.Id, [parent.Id]), default)).IsSuccess.Should().BeTrue();
        else
            (await new RestoreHabitCommandHandler(habits, gate, streaks, goals, work, dates, cache)
                .Handle(new RestoreHabitCommand(user.Id, parent.Id), default)).IsSuccess.Should().BeTrue();

        await goals.Received(1).SyncDerivedGoalsAsync(user.Id,
            Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Single() == goal.Id), Today, false, Arg.Any<CancellationToken>());
    }

    private static Habit NewHabit(Guid userId, Guid? parentId) =>
        Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, userId, "Habit",
            FrequencyUnit.Day, 1, Today, ParentHabitId: parentId)).Value;

    private static IUnitOfWork Work(OrbitDbContext context)
    {
        var work = Substitute.For<IUnitOfWork>();
        work.SaveChangesAsync(Arg.Any<CancellationToken>()).Returns(call => context.SaveChangesAsync(call.Arg<CancellationToken>()));
        work.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task<Result>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task<Result>>>(0)(call.ArgAt<CancellationToken>(1)));
        work.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task>>(0)(call.ArgAt<CancellationToken>(1)));
        return work;
    }
}
