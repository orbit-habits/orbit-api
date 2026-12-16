using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;
using Orbit.Application.Common;
using Orbit.Application.Gamification.Services;
using Orbit.Application.Goals.Services;
using Orbit.Application.Habits.Commands;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Services;

namespace Orbit.Infrastructure.Tests.Persistence;

public class BulkRestoreRoundTripTests
{
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1);
    private static readonly DateTime DeletedAt = DateTime.UtcNow.AddHours(-1);

    [Fact]
    public async Task Restore_SelectCountIsConstantAndEachRestoredHabitIsOneWrite()
    {
        var small = await RunMany(10);
        var large = await RunMany(80);

        large.Selects.Should().Be(small.Selects);
        (large.Writes - small.Writes).Should().Be(70);
    }

    [Fact]
    public async Task Restore_UnknownAndOtherAccountIds_FailThatItemAndRestoreTheRest()
    {
        using var scenario = new Scenario();
        var own = scenario.Deleted("Own");
        var stranger = User.Create("Other user", "other@example.com").Value;
        scenario.Add(stranger);
        var other = scenario.Deleted("Other", owner: stranger.Id);
        var unknown = Guid.NewGuid();

        var result = await scenario.Restore(own.Id, other.Id, unknown);

        result.Value.Results.Select(item => item.Status).Should()
            .Equal(BulkItemStatus.Success, BulkItemStatus.Failed, BulkItemStatus.Failed);
        (await scenario.IsDeleted(own.Id)).Should().BeFalse();
        (await scenario.IsDeleted(other.Id)).Should().BeTrue();
    }

    [Fact]
    public async Task Restore_Parent_BringsBackOnlyTheSubHabitsOfTheSameDelete()
    {
        using var scenario = new Scenario();
        var parent = scenario.Deleted("Parent");
        var child = scenario.Deleted("Child", parent.Id);
        var earlier = scenario.Deleted("Earlier", parent.Id, DeletedAt.AddDays(-2));

        var result = await scenario.Restore(parent.Id);

        result.Value.Results.Single().CascadedHabitIds.Should().Equal(child.Id);
        (await scenario.IsDeleted(child.Id)).Should().BeFalse();
        (await scenario.IsDeleted(earlier.Id)).Should().BeTrue();
    }

    [Fact]
    public async Task Restore_RootsOverTheFreeLimit_RefusesTheWholeCallAndKeepsThemDeleted()
    {
        using var scenario = new Scenario(freeMaxHabits: 3);
        scenario.Live("One");
        scenario.Live("Two");
        var first = scenario.Deleted("First");
        var second = scenario.Deleted("Second");

        var refused = await scenario.Restore(first.Id, second.Id);
        var allowed = await scenario.Restore(first.Id);

        refused.ErrorCode.Should().Be(ErrorMessages.HabitLimitReached.Code);
        allowed.IsSuccess.Should().BeTrue();
        (await scenario.IsDeleted(first.Id)).Should().BeFalse();
        (await scenario.IsDeleted(second.Id)).Should().BeTrue();
    }

    [Fact]
    public async Task Restore_HabitOfADerivedGoal_SyncsTheGoalProgress()
    {
        using var scenario = new Scenario();
        var habit = scenario.Live("Water");
        var goal = Goal.Create(new Goal.CreateGoalParams(scenario.User.Id, "Water streak", 10, "days", Type: GoalType.Streak)).Value;
        goal.AddHabit(habit);
        habit.Log(Today.AddDays(1), advanceDueDate: false).IsSuccess.Should().BeTrue();
        habit.SoftDelete(DeletedAt);
        scenario.Add(goal);

        await scenario.Restore(habit.Id);

        (await scenario.Goal(goal.Id)).CurrentValue.Should().Be(1);
    }

    private static async Task<(int Selects, int Writes)> RunMany(int count)
    {
        using var scenario = new Scenario();
        var ids = Enumerable.Range(0, count).Select(index => scenario.Deleted($"Habit {index}").Id).ToArray();

        var result = await scenario.Restore(ids);

        result.Value.Results.Should().OnlyContain(item => item.Status == BulkItemStatus.Success);
        return (scenario.Counter.SelectCommandCount, scenario.Counter.WriteCommandCount);
    }

    private sealed class Scenario : IDisposable
    {
        private readonly SqliteOrbitDbContextFactory _factory;
        private readonly MemoryCache _memory = new(new MemoryCacheOptions());

        public Scenario(int? freeMaxHabits = null)
        {
            _factory = new SqliteOrbitDbContextFactory(Counter);
            Add(User);
            if (freeMaxHabits is { } max)
                Add(AppConfig.Create(AppConfigKeys.FreeMaxHabits, max.ToString()));
        }

        public CountingDbCommandInterceptor Counter { get; } = new();

        public User User { get; } = User.Create("Restore user", "restore@example.com").Value;

        public void Add(object entity) => _factory.Context.Add(entity);

        public Habit Live(string title)
        {
            var habit = Habit.Create(new HabitCreateParams(
                HabitSchedule.Recurring, User.Id, title, FrequencyUnit.Day, 1, Today)).Value;
            Add(habit);
            return habit;
        }

        public Habit Deleted(string title, Guid? parentId = null, DateTime? at = null, Guid? owner = null)
        {
            var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, owner ?? User.Id, title,
                FrequencyUnit.Day, 1, Today, ParentHabitId: parentId)).Value;
            habit.SoftDelete(at ?? DeletedAt);
            Add(habit);
            return habit;
        }

        public async Task<Result<BulkRestoreResult>> Restore(params Guid[] ids)
        {
            var db = _factory.Context;
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            var users = new GenericRepository<User>(db);
            var habits = new GenericRepository<Habit>(db);
            var work = new UnitOfWork(db, new DatabaseConnectionSettings());
            var distributed = Substitute.For<IDistributedCache>();
            distributed.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((byte[]?)null);
            var dates = new UserDateService(users, distributed, TimeProvider.System, work);
            var gate = new PayGateService(habits, users, new AppConfigService(db, _memory), dates,
                Substitute.For<IFeatureFlagService>());
            var streaks = new UserStreakService(new UserStreakRepositories(users,
                new GenericRepository<HabitLog>(db), new GenericRepository<StreakFreeze>(db)),
                dates, new HabitScheduleSnapshotStore(habits));
            var gamification = new GamificationService(
                new GamificationRepositories(users, habits, new GenericRepository<HabitLog>(db),
                    new GenericRepository<Goal>(db), new GenericRepository<UserAchievement>(db),
                    new GenericRepository<Notification>(db), new GenericRepository<XpAwardLog>(db),
                    new FoundingAchievementReader(db)),
                Substitute.For<Hangfire.IBackgroundJobClient>(), dates, new XpAwarder(new GenericRepository<XpAwardLog>(db)),
                work, Substitute.For<IFeatureFlagService>(),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<GamificationService>.Instance,
                new HabitScheduleSnapshotStore(habits));
            var goals = new GoalCompletionService(new GenericRepository<Goal>(db), gamification, work, dates);
            Counter.Reset();
            return await new BulkRestoreHabitsCommandHandler(habits, gate, streaks, goals, work, dates, _memory)
                .Handle(new BulkRestoreHabitsCommand(User.Id, ids), default);
        }

        public async Task<bool> IsDeleted(Guid id)
        {
            _factory.Context.ChangeTracker.Clear();
            return (await _factory.Context.Habits.IgnoreQueryFilters().AsNoTracking().SingleAsync(h => h.Id == id)).IsDeleted;
        }

        public async Task<Goal> Goal(Guid id)
        {
            _factory.Context.ChangeTracker.Clear();
            return await _factory.Context.Goals.AsNoTracking().SingleAsync(g => g.Id == id);
        }

        public void Dispose()
        {
            _factory.Dispose();
            _memory.Dispose();
        }
    }
}
