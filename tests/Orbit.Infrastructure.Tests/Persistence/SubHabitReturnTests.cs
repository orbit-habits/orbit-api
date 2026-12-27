using System.Text.Json;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Gamification.Services;
using Orbit.Application.Goals.Services;
using Orbit.Application.Habits.Commands;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Tests.Persistence;

/// <summary>
/// The parent can change its kind while a sub-habit is deleted or completed. A task with no date then comes back inside a
/// dated habit, and no list shows it.
/// </summary>
public sealed class SubHabitReturnTests
{
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);

    public enum Way { Restore, BulkRestore, Reopen, BulkReopen, ReopenInTheConversation }

    [Theory]
    [InlineData(Way.Restore)]
    [InlineData(Way.BulkRestore)]
    [InlineData(Way.Reopen)]
    [InlineData(Way.BulkReopen)]
    [InlineData(Way.ReopenInTheConversation)]
    public async Task ATaskWithNoDate_ReturnsOutsideItsDatedParent(Way way)
    {
        (await ReturnAsync(way, HabitSchedule.Recurring)).ParentHabitId.Should().BeNull();
    }

    [Theory]
    [InlineData(Way.Restore)]
    [InlineData(Way.BulkRestore)]
    [InlineData(Way.Reopen)]
    [InlineData(Way.BulkReopen)]
    [InlineData(Way.ReopenInTheConversation)]
    public async Task ATaskWithNoDate_ReturnsInsideItsParentWithNoDate(Way way)
    {
        (await ReturnAsync(way, HabitSchedule.General)).ParentHabitId.Should().NotBeNull();
    }

    private static async Task<Habit> ReturnAsync(Way way, HabitSchedule parentSchedule)
    {
        using var factory = new SqliteOrbitDbContextFactory();
        var user = User.Create("Return User", "return@example.com").Value;
        var parent = Habit.Create(parentSchedule == HabitSchedule.General
            ? new HabitCreateParams(HabitSchedule.General, user.Id, "Parent", null, null, Today)
            : new HabitCreateParams(parentSchedule, user.Id, "Parent", FrequencyUnit.Day, 1, Today)).Value;
        var child = Habit.Create(new HabitCreateParams(HabitSchedule.General, user.Id, "Task", null, null, Today, ParentHabitId: parent.Id)).Value;
        if (way is Way.Restore or Way.BulkRestore)
            child.SoftDelete();
        else
            child.Log(Today).IsSuccess.Should().BeTrue();
        await using (var seed = factory.CreateContext())
        {
            seed.AddRange(user, parent, child);
            await seed.SaveChangesAsync();
        }

        await using (var context = factory.CreateContext())
            (await RunAsync(way, context, user.Id, child.Id)).Should().BeTrue();

        await using var read = factory.CreateContext();
        var returned = await read.Habits.AsNoTracking().SingleAsync(habit => habit.Id == child.Id);
        returned.IsCompleted.Should().BeFalse();
        return returned;
    }

    private static async Task<bool> RunAsync(Way way, OrbitDbContext context, Guid userId, Guid habitId)
    {
        var habits = new GenericRepository<Habit>(context);
        var logs = new GenericRepository<HabitLog>(context);
        var work = new UnitOfWork(context, new DatabaseConnectionSettings());
        var gate = Substitute.For<IPayGateService>();
        gate.CanCreateHabits(userId, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(Result.Success());
        var dates = Substitute.For<IUserDateService>();
        dates.GetUserTodayAsync(userId, Arg.Any<CancellationToken>()).Returns(Today);
        var streaks = Substitute.For<IUserStreakService>();
        var goals = Substitute.For<IGoalCompletionService>();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        await using var commands = new ServiceCollection().AddLogging()
            .AddMediatR(options => options.RegisterServicesFromAssemblyContaining<UnlogHabitTool>()).BuildServiceProvider();
        var mediator = commands.GetRequiredService<IMediator>();

        switch (way)
        {
            case Way.Restore:
                return (await new RestoreHabitCommandHandler(habits, gate, streaks, goals, work, dates, cache)
                    .Handle(new RestoreHabitCommand(userId, habitId), default)).IsSuccess;
            case Way.BulkRestore:
                return (await new BulkRestoreHabitsCommandHandler(habits, gate, streaks, goals, work, dates, cache)
                    .Handle(new BulkRestoreHabitsCommand(userId, [habitId]), default)).IsSuccess;
            case Way.Reopen:
                return (await new LogHabitCommandHandler(
                    new LogHabitRepositories(habits, logs, new GenericRepository<User>(context),
                        new GenericRepository<SentReminder>(context), new GenericRepository<Notification>(context)),
                    new LogHabitServices(dates, streaks, Substitute.For<IGamificationService>(), goals, mediator, gate),
                    work, cache, NullLogger<LogHabitCommandHandler>.Instance)
                    .Handle(new LogHabitCommand(userId, habitId), default)).IsSuccess;
            case Way.BulkReopen:
                return (await new BulkUnlogHabitsCommandHandler(habits, logs, dates, gate, streaks, goals, work, cache)
                    .Handle(new BulkUnlogHabitsCommand(userId, [new BulkUnlogItem(habitId)]), default)).Value.Results
                    .Single().Status == BulkItemStatus.Success;
            default:
                return (await new UnlogHabitTool(habits, dates, work, gate, streaks, goals, mediator)
                    .ExecuteAsync(JsonSerializer.SerializeToElement(new { habit_id = habitId }), userId, default)).Success;
        }
    }
}
