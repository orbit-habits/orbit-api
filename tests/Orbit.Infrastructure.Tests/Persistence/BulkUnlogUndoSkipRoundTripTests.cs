using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;
using Orbit.Application.Common;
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

public class BulkUnlogUndoSkipRoundTripTests
{
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);

    [Fact]
    public async Task Unlog_EightyHabits_RunsTheSameSelectsAsTen()
    {
        var small = await RunUnlog(10);
        var large = await RunUnlog(80);

        large.Should().Be(small);
    }

    [Fact]
    public async Task Unlog_UnknownOtherAccountAndNotLoggedItems_FailAloneAndTheRestIsUnlogged()
    {
        using var scenario = new Scenario();
        var logged = scenario.Logged("Logged");
        var notLogged = scenario.Live("Not logged");
        var stranger = scenario.Stranger();
        var foreign = scenario.Logged("Foreign", stranger.Id);

        var result = await scenario.Unlog(logged.Id, notLogged.Id, foreign.Id, Guid.NewGuid());

        result.Value.Results.Select(item => item.Status).Should().Equal(
            BulkItemStatus.Success, BulkItemStatus.Failed, BulkItemStatus.Failed, BulkItemStatus.Failed);
        (await scenario.Reload(logged.Id)).Logs.Should().OnlyContain(log => log.IsDeleted);
        (await scenario.Reload(foreign.Id)).Logs.Should().OnlyContain(log => !log.IsDeleted);
    }

    [Fact]
    public async Task Unlog_ADateBeyondTheOverdueWindow_FailsAloneWithTheSingleUnlogError()
    {
        using var scenario = new Scenario();
        var beyond = Today.AddDays(-AppConstants.DefaultOverdueWindowDays - 1);
        var old = scenario.LoggedOn("Old", beyond);
        var edge = scenario.LoggedOn("Edge", Today.AddDays(-AppConstants.DefaultOverdueWindowDays));
        var recent = scenario.Logged("Recent");

        var result = await scenario.Unlog(
            new BulkUnlogItem(old.Id, beyond),
            new BulkUnlogItem(edge.Id, Today.AddDays(-AppConstants.DefaultOverdueWindowDays)),
            new BulkUnlogItem(recent.Id));

        result.Value.Results.Select(item => item.Status).Should().Equal(
            BulkItemStatus.Failed, BulkItemStatus.Success, BulkItemStatus.Success);
        result.Value.Results[0].ErrorCode.Should().Be(ErrorMessages.BeyondOverdueWindow.Code);
        (await scenario.Reload(old.Id)).Logs.Should().OnlyContain(log => !log.IsDeleted);
        (await scenario.Reload(edge.Id)).Logs.Should().OnlyContain(log => log.IsDeleted);
    }

    [Fact]
    public async Task UndoSkip_EightyHabits_RunsTheSameSelectsAsTen()
    {
        var small = await RunUndoSkip(10);
        var large = await RunUndoSkip(80);

        large.Should().Be(small);
    }

    [Fact]
    public async Task UndoSkip_OwnAndForeignAndUnknownSkips_RestoreOnlyTheOwnSchedule()
    {
        using var scenario = new Scenario();
        var own = scenario.Live("Own");
        var stranger = scenario.Stranger();
        var foreign = scenario.Live("Foreign", stranger.Id);
        var dueBefore = own.NextDueDate;
        var skips = await scenario.Skip(own, foreign);

        var result = await scenario.UndoSkip((own.Id, skips[0]), (foreign.Id, skips[1]), (own.Id, Guid.NewGuid()));

        result.Value.Results.Select(item => item.Status).Should().Equal(
            BulkItemStatus.Success, BulkItemStatus.Failed, BulkItemStatus.Failed);
        (await scenario.Reload(own.Id)).NextDueDate.Should().Be(dueBefore);
        (await scenario.Reload(foreign.Id)).NextDueDate.Should().BeAfter(dueBefore);
    }

    [Fact]
    public async Task UndoSkip_ARepeatedItem_IsOneWriteAndTheOthersStillRestore()
    {
        using var scenario = new Scenario();
        var first = scenario.Live("First");
        var second = scenario.Live("Second");
        var dueBefore = first.NextDueDate;
        var skips = await scenario.Skip(first, second);

        var result = await scenario.UndoSkip((first.Id, skips[0]), (first.Id, skips[0]), (second.Id, skips[1]));

        result.IsSuccess.Should().BeTrue(result.Error);
        result.Value.Results.Should().OnlyContain(item => item.Status == BulkItemStatus.Success);
        (await scenario.Reload(first.Id)).NextDueDate.Should().Be(dueBefore);
        (await scenario.Reload(second.Id)).NextDueDate.Should().Be(dueBefore);
    }

    private static async Task<(int Selects, int Writes)> RunUnlog(int count)
    {
        using var scenario = new Scenario();
        var ids = Enumerable.Range(0, count).Select(index => scenario.Logged($"Habit {index}").Id).ToArray();

        var result = await scenario.Unlog(ids);

        result.Value.Results.Should().OnlyContain(item => item.Status == BulkItemStatus.Success);
        return (scenario.Counter.SelectCommandCount, scenario.Counter.WriteCommandCount - count * 2);
    }

    private static async Task<(int Selects, int Writes)> RunUndoSkip(int count)
    {
        using var scenario = new Scenario();
        var habits = Enumerable.Range(0, count).Select(index => scenario.Live($"Habit {index}")).ToArray();
        var skips = await scenario.Skip(habits);

        var result = await scenario.UndoSkip(habits.Select((habit, index) => (habit.Id, skips[index])).ToArray());

        result.Value.Results.Should().OnlyContain(item => item.Status == BulkItemStatus.Success);
        return (scenario.Counter.SelectCommandCount, scenario.Counter.WriteCommandCount - count * 2);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(40)]
    public async Task BulkSkip_WithSkipIds_IsUndoneByTheBulkUndoInAConstantNumberOfReads(int count)
    {
        using var scenario = new Scenario();
        var items = Enumerable.Range(0, count)
            .Select(index => new BulkSkipItem(scenario.Live($"Habit {index}").Id, Today, Guid.NewGuid())).ToArray();

        var skipped = await scenario.BulkSkip(items);
        var selects = scenario.Counter.SelectCommandCount;
        var due = (await scenario.Reload(items[^1].HabitId)).NextDueDate;
        var undone = await scenario.UndoSkip([.. items.Select(item => (item.HabitId, item.SkipId!.Value))]);

        skipped.Value.Results.Should().OnlyContain(item => item.Status == BulkItemStatus.Success);
        selects.Should().BeLessThan(16, "the receipts take one read for the whole call");
        due.Should().BeAfter(Today, "the skip moved the habit");
        undone.Value.Results.Should().OnlyContain(item => item.Status == BulkItemStatus.Success);
        (await scenario.Reload(items[^1].HabitId)).NextDueDate.Should().Be(Today);
    }

    [Fact]
    public async Task BulkSkip_TheSameSkipIdsAgain_SucceedAndSkipNothingMore()
    {
        using var scenario = new Scenario();
        var item = new BulkSkipItem(scenario.Live("Read").Id, Today, Guid.NewGuid());
        await scenario.BulkSkip(item);
        var due = (await scenario.Reload(item.HabitId)).NextDueDate;

        var again = await scenario.BulkSkip(item);

        again.Value.Results.Should().ContainSingle().Which.Status.Should().Be(BulkItemStatus.Success);
        (await scenario.Reload(item.HabitId)).NextDueDate.Should().Be(due);
    }

    [Fact]
    public async Task BulkSkip_ASkipIdOfAnotherHabit_FailsAlone()
    {
        using var scenario = new Scenario();
        var first = new BulkSkipItem(scenario.Live("Read").Id, Today, Guid.NewGuid());
        var other = scenario.Live("Walk");
        await scenario.BulkSkip(first);

        var result = await scenario.BulkSkip(new BulkSkipItem(other.Id, Today, first.SkipId));

        var failed = result.Value.Results.Should().ContainSingle().Subject;
        failed.Status.Should().Be(BulkItemStatus.Failed);
        failed.ErrorCode.Should().Be(DomainErrors.SkipUndoConflict.Code);
        (await scenario.Reload(other.Id)).NextDueDate.Should().Be(Today);
    }

    [Fact]
    public async Task BulkSkip_TwoDaysOfOneHabit_OnlyTheLastSkipCanBeUndone()
    {
        using var scenario = new Scenario();
        var habit = scenario.Overdue("Read");
        var first = new BulkSkipItem(habit.Id, Today.AddDays(-1), Guid.NewGuid());
        var second = new BulkSkipItem(habit.Id, Today, Guid.NewGuid());
        var skipped = await scenario.BulkSkip(first, second);

        var early = await scenario.UndoSkip((habit.Id, first.SkipId!.Value));
        var last = await scenario.UndoSkip((habit.Id, second.SkipId!.Value));

        skipped.Value.Results.Should().OnlyContain(item => item.Status == BulkItemStatus.Success);
        early.Value.Results.Single().ErrorCode.Should().Be(DomainErrors.SkipUndoConflict.Code);
        last.Value.Results.Single().Status.Should().Be(BulkItemStatus.Success);
        (await scenario.Reload(habit.Id)).NextDueDate.Should().Be(Today);
    }

    private sealed class Scenario : IDisposable
    {
        private readonly SqliteOrbitDbContextFactory _factory;
        private readonly MemoryCache _memory = new(new MemoryCacheOptions());

        public Scenario()
        {
            _factory = new SqliteOrbitDbContextFactory(Counter);
            _factory.Context.Add(User);
        }

        public CountingDbCommandInterceptor Counter { get; } = new();

        public User User { get; } = User.Create("Bulk user", "bulk@example.com").Value;

        public User Stranger()
        {
            var stranger = User.Create("Other user", "other@example.com").Value;
            _factory.Context.Add(stranger);
            return stranger;
        }

        public Habit Live(string title, Guid? owner = null)
        {
            var habit = Habit.Create(new HabitCreateParams(
                HabitSchedule.Recurring, owner ?? User.Id, title, FrequencyUnit.Day, 1, Today)).Value;
            _factory.Context.Add(habit);
            return habit;
        }

        public Habit Overdue(string title)
        {
            var habit = Habit.Create(new HabitCreateParams(
                HabitSchedule.Recurring, User.Id, title, FrequencyUnit.Day, 1, Today.AddDays(-1))).Value;
            _factory.Context.Add(habit);
            return habit;
        }

        public Habit Logged(string title, Guid? owner = null)
        {
            var habit = Live(title, owner);
            habit.Log(Today, advanceDueDate: false).IsSuccess.Should().BeTrue();
            return habit;
        }

        public Habit LoggedOn(string title, DateOnly date)
        {
            var habit = Live(title);
            habit.Log(date, advanceDueDate: false).IsSuccess.Should().BeTrue();
            return habit;
        }

        public Task<Result<BulkUnlogResult>> Unlog(params Guid[] ids) =>
            Unlog([.. ids.Select(id => new BulkUnlogItem(id))]);

        public async Task<Result<BulkUnlogResult>> Unlog(params BulkUnlogItem[] items)
        {
            var services = await Prepare();
            var handler = new BulkUnlogHabitsCommandHandler(services.Habits, services.Logs, services.Dates, services.Gate,
                services.Streaks, services.Goals, services.Work, _memory);
            Counter.Reset();
            return await handler.Handle(new BulkUnlogHabitsCommand(User.Id, items), default);
        }

        public async Task<Result<BulkSkipResult>> BulkSkip(params BulkSkipItem[] items)
        {
            var services = await Prepare();
            var handler = new BulkSkipHabitsCommandHandler(services.Habits, services.Logs, services.Dates, services.Work, _memory,
                services.Repositories.Notifications, services.Repositories.SkipUndos);
            Counter.Reset();
            return await handler.Handle(new BulkSkipHabitsCommand(User.Id, items), default);
        }

        public async Task<Guid[]> Skip(params Habit[] habits)
        {
            var services = await Prepare();
            var skips = new List<Guid>();
            foreach (var habit in habits)
            {
                var handler = new SkipHabitCommandHandler(services.Repositories, services.Dates, services.Goals, services.Work, _memory);
                var skipped = await handler.Handle(new SkipHabitCommand(habit.UserId, habit.Id), default);
                skipped.IsSuccess.Should().BeTrue(skipped.Error);
                skips.Add(skipped.Value.SkipId);
            }
            return [.. skips];
        }

        public async Task<Result<BulkUndoSkipResult>> UndoSkip(params (Guid HabitId, Guid SkipId)[] items)
        {
            var services = await Prepare();
            var handler = new BulkUndoSkipHabitsCommandHandler(services.Repositories, services.Dates, services.Goals,
                services.Gate, services.Work, new HabitSkipUndoWriter(_factory.Context), _memory);
            Counter.Reset();
            return await handler.Handle(
                new BulkUndoSkipHabitsCommand(User.Id, [.. items.Select(item => new BulkUndoSkipItem(item.HabitId, item.SkipId))]), default);
        }

        public async Task<Habit> Reload(Guid id)
        {
            _factory.Context.ChangeTracker.Clear();
            return await _factory.Context.Habits.IgnoreQueryFilters().AsNoTracking()
                .Include(habit => habit.Logs).SingleAsync(habit => habit.Id == id);
        }

        private async Task<Services> Prepare()
        {
            var db = _factory.Context;
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            var users = new GenericRepository<User>(db);
            var habits = new GenericRepository<Habit>(db);
            var logs = new GenericRepository<HabitLog>(db);
            var work = new UnitOfWork(db, new DatabaseConnectionSettings());
            var distributed = Substitute.For<IDistributedCache>();
            distributed.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((byte[]?)null);
            var dates = new UserDateService(users, distributed, TimeProvider.System, work);
            var streaks = new UserStreakService(new UserStreakRepositories(users, logs, new GenericRepository<StreakFreeze>(db)),
                dates, new HabitScheduleSnapshotStore(habits));
            var goals = new GoalCompletionService(new GenericRepository<Goal>(db), Substitute.For<IGamificationService>(), work, dates);
            var gate = new PayGateService(habits, users, new AppConfigService(db, _memory), dates, Substitute.For<IFeatureFlagService>());
            var repositories = new SkipHabitRepositories(habits, logs, new GenericRepository<HabitSkipUndo>(db),
                new GenericRepository<Notification>(db));
            return new Services(habits, logs, dates, gate, streaks, goals, work, repositories);
        }

        public void Dispose()
        {
            _factory.Dispose();
            _memory.Dispose();
        }

        private sealed record Services(
            IGenericRepository<Habit> Habits, IGenericRepository<HabitLog> Logs, IUserDateService Dates, IPayGateService Gate,
            IUserStreakService Streaks, IGoalCompletionService Goals, IUnitOfWork Work, SkipHabitRepositories Repositories);
    }
}
