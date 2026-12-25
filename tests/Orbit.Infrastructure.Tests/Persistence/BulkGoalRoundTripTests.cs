using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Orbit.Application.Goals.Commands;
using Orbit.Application.Goals.Services;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Tests.Persistence;

public class BulkGoalRoundTripTests
{
    private static readonly DateOnly Today = new(2026, 6, 1);

    [Theory]
    [InlineData("delete", 1)]
    [InlineData("restore", 1)]
    [InlineData("update", 1)]
    [InlineData("create", 1)]
    public async Task Batch_SaveCountIsOneAndSelectCountIsConstant(string operation, int writesPerGoal)
    {
        var small = await Run(operation, 10);
        var large = await Run(operation, 80);

        var expectedSaves = operation == "create" ? 2 : 1;
        small.Saves.Should().Be(expectedSaves);
        large.Saves.Should().Be(expectedSaves);
        large.Selects.Should().Be(small.Selects);
        (large.Writes - small.Writes).Should().Be(writesPerGoal * 70);
    }

    [Fact]
    public async Task Delete_SkipsGoalOfAnotherAccountAndReportsNotFound()
    {
        using var world = await World.CreateAsync(2);
        var foreign = await world.AddForeignGoalAsync();

        var result = await world.Delete([world.Goals[0].Id, foreign, Guid.NewGuid(), world.Goals[1].Id]);

        result.Results.Select(r => r.Status).Should().Equal(
            BulkGoalStatus.Success, BulkGoalStatus.NotFound, BulkGoalStatus.NotFound, BulkGoalStatus.Success);
        var deleted = await world.DeletedIdsAsync();
        deleted.Should().BeEquivalentTo(world.Goals.Select(g => g.Id));
        deleted.Should().NotContain(foreign);
    }

    [Fact]
    public async Task Update_AppliesValidItemsAndReportsTheOthers()
    {
        using var world = await World.CreateAsync(2);
        var foreign = await world.AddForeignGoalAsync();

        var result = await world.Handle(new BulkUpdateGoalsCommand(world.User.Id,
        [
            new BulkGoalUpdateItem(world.Goals[0].Id, Title: "Renamed"),
            new BulkGoalUpdateItem(world.Goals[1].Id, Title: " "),
            new BulkGoalUpdateItem(foreign, Title: "Taken"),
            new BulkGoalUpdateItem(world.Goals[0].Id)
        ]));

        result.Results.Select(r => r.Status).Should().Equal(
            BulkGoalStatus.Success, BulkGoalStatus.Invalid, BulkGoalStatus.NotFound, BulkGoalStatus.Invalid);
        var titles = await world.TitlesAsync();
        titles[world.Goals[0].Id].Should().Be("Renamed");
        titles[world.Goals[1].Id].Should().Be("Goal 1");
        titles[foreign].Should().Be("Foreign");
    }

    [Fact]
    public async Task Update_StatusAndProgressCompleteGoalsThroughOneCompletionCall()
    {
        using var world = await World.CreateAsync(3);

        var result = await world.Handle(new BulkUpdateGoalsCommand(world.User.Id,
        [
            new BulkGoalUpdateItem(world.Goals[0].Id, Status: GoalStatus.Completed),
            new BulkGoalUpdateItem(world.Goals[1].Id, CurrentValue: 10m),
            new BulkGoalUpdateItem(world.Goals[2].Id, CurrentValue: 3m, Note: "Partway")
        ]));

        result.AppliedCount.Should().Be(3);
        var goals = (await world.GoalsAsync()).ToDictionary(g => g.Id);
        goals[world.Goals[0].Id].Status.Should().Be(GoalStatus.Completed);
        goals[world.Goals[1].Id].Status.Should().Be(GoalStatus.Completed);
        goals[world.Goals[2].Id].Status.Should().Be(GoalStatus.Active);
        goals[world.Goals[2].Id].CurrentValue.Should().Be(3m);
        (await world.CompletionAwardsAsync(world.Goals[0].Id)).Should().Be(1);
        (await world.CompletionAwardsAsync(world.Goals[1].Id)).Should().Be(1);
        (await world.CompletionAwardsAsync(world.Goals[2].Id)).Should().Be(0);
    }

    [Theory]
    [InlineData(GoalStatus.Active)]
    [InlineData(GoalStatus.Abandoned)]
    public async Task Update_ProgressThenAStatusThatLeavesCompletedSavesWithoutAnAward(GoalStatus status)
    {
        using var world = await World.CreateAsync(2);

        var result = await world.Handle(new BulkUpdateGoalsCommand(world.User.Id,
        [
            new BulkGoalUpdateItem(world.Goals[0].Id, CurrentValue: 10m, Status: status),
            new BulkGoalUpdateItem(world.Goals[1].Id, Title: "Renamed")
        ]));

        result.Results.Select(r => r.Status).Should().OnlyContain(s => s == BulkGoalStatus.Success);
        var goals = (await world.GoalsAsync()).ToDictionary(g => g.Id);
        goals[world.Goals[0].Id].Status.Should().Be(status);
        goals[world.Goals[1].Id].Title.Should().Be("Renamed");
        (await world.CompletionAwardsAsync(world.Goals[0].Id)).Should().Be(0);
    }

    [Fact]
    public async Task Update_FieldEditThatCompletesThenAStatusThatReopensSavesWithoutAnAward()
    {
        using var world = await World.CreateAsync(1);
        await world.Handle(new BulkUpdateGoalsCommand(world.User.Id, [new BulkGoalUpdateItem(world.Goals[0].Id, CurrentValue: 5m)]));

        var result = await world.Handle(new BulkUpdateGoalsCommand(world.User.Id,
            [new BulkGoalUpdateItem(world.Goals[0].Id, TargetValue: 5m, Status: GoalStatus.Active)]));

        result.AppliedCount.Should().Be(1);
        (await world.GoalsAsync()).Single().Status.Should().Be(GoalStatus.Active);
        (await world.CompletionAwardsAsync(world.Goals[0].Id)).Should().Be(0);
    }

    [Fact]
    public async Task Update_RejectedItemChangesNothingAndTheValidItemNextToItStillSaves()
    {
        using var world = await World.CreateAsync(2);
        await world.Handle(new BulkUpdateGoalsCommand(world.User.Id, [new BulkGoalUpdateItem(world.Goals[0].Id, CurrentValue: 5m)]));

        var result = await world.Handle(new BulkUpdateGoalsCommand(world.User.Id,
        [
            new BulkGoalUpdateItem(world.Goals[0].Id, TargetValue: 5m, CurrentValue: 7m),
            new BulkGoalUpdateItem(world.Goals[1].Id, Title: "Fine"),
            new BulkGoalUpdateItem(world.Goals[1].Id, Status: (GoalStatus)99)
        ]));

        result.Results.Select(r => r.Status).Should().Equal(BulkGoalStatus.Invalid, BulkGoalStatus.Success, BulkGoalStatus.Invalid);
        var goals = (await world.GoalsAsync()).ToDictionary(g => g.Id);
        goals[world.Goals[0].Id].TargetValue.Should().Be(10m);
        goals[world.Goals[0].Id].Status.Should().Be(GoalStatus.Active);
        goals[world.Goals[1].Id].Title.Should().Be("Fine");
        (await world.CompletionAwardsAsync(world.Goals[0].Id)).Should().Be(0);
    }

    [Fact]
    public async Task Update_TitleKeepsAStoredPastDeadlineAndTheStatusSetByHand()
    {
        using var world = await World.CreateAsync(1);
        var id = world.Goals[0].Id;
        var past = Today.AddDays(-1);
        await world.Handle(new BulkUpdateGoalsCommand(world.User.Id,
            [new BulkGoalUpdateItem(id, Status: GoalStatus.Completed)]));
        await world.Db.Goals.Where(g => g.Id == id).ExecuteUpdateAsync(s => s.SetProperty(g => g.Deadline, past));
        world.Db.ChangeTracker.Clear();

        var result = await world.Handle(new BulkUpdateGoalsCommand(world.User.Id,
            [new BulkGoalUpdateItem(id, Title: "Renamed", Deadline: past)]));

        result.Results.Single().Status.Should().Be(BulkGoalStatus.Success);
        var goal = (await world.GoalsAsync()).Single();
        goal.Title.Should().Be("Renamed");
        goal.Deadline.Should().Be(past);
        goal.Status.Should().Be(GoalStatus.Completed);
    }

    [Theory]
    [MemberData(nameof(BadItems))]
    public async Task Update_RefusesAnItemOverALimitOrWithAClearFlagBesideItsValue(BulkGoalUpdateItem template)
    {
        using var world = await World.CreateAsync(2);

        var result = await world.Handle(new BulkUpdateGoalsCommand(world.User.Id,
            [template with { GoalId = world.Goals[0].Id }, new BulkGoalUpdateItem(world.Goals[1].Id, Title: "Fine")]));

        result.Results.Select(r => r.Status).Should().Equal(BulkGoalStatus.Invalid, BulkGoalStatus.Success);
        (await world.TitlesAsync())[world.Goals[0].Id].Should().Be("Goal 0");
    }

    public static TheoryData<BulkGoalUpdateItem> BadItems => new()
    {
        new BulkGoalUpdateItem(Guid.Empty, Title: new string('t', 201)),
        new BulkGoalUpdateItem(Guid.Empty, Unit: new string('u', 51)),
        new BulkGoalUpdateItem(Guid.Empty, Description: new string('d', 501)),
        new BulkGoalUpdateItem(Guid.Empty, CurrentValue: 1m, Note: new string('n', 501)),
        new BulkGoalUpdateItem(Guid.Empty, Description: "Text", ClearDescription: true),
        new BulkGoalUpdateItem(Guid.Empty, Deadline: Today.AddDays(5), ClearDeadline: true)
    };

    [Fact]
    public async Task Create_ReportsAGoalOverTheHabitLimitAndCreatesTheRest()
    {
        using var world = await World.CreateAsync(0);
        var tooMany = Enumerable.Range(0, 21).Select(_ => Guid.NewGuid()).ToList();

        var result = await world.Handle(new BulkCreateGoalsCommand(world.User.Id,
        [
            new BulkGoalCreateItem("Over", null, 5, "km", HabitIds: tooMany),
            new BulkGoalCreateItem("Fine", null, 5, "km"),
            new BulkGoalCreateItem("", null, 5, "km")
        ]));

        result.Results.Select(r => r.Status).Should().Equal(
            BulkGoalStatus.Invalid, BulkGoalStatus.Success, BulkGoalStatus.Invalid);
        (await world.TitlesAsync()).Values.Should().BeEquivalentTo(["Fine"]);
    }

    [Fact]
    public async Task Create_RefusesAnItemOverALimitOrOfAnUnknownTypeAndCreatesTheRest()
    {
        using var world = await World.CreateAsync(0);

        var result = await world.Handle(new BulkCreateGoalsCommand(world.User.Id,
        [
            new BulkGoalCreateItem("Run", null, 5, new string('u', 51)),
            new BulkGoalCreateItem(new string('t', 201), null, 5, "km"),
            new BulkGoalCreateItem("Long", new string('d', 501), 5, "km"),
            new BulkGoalCreateItem("Typed", null, 5, "km", Type: (GoalType)99),
            new BulkGoalCreateItem("Read", null, 3, "books")
        ]));

        result.Results.Select(r => r.Status).Should().Equal(
            BulkGoalStatus.Invalid, BulkGoalStatus.Invalid, BulkGoalStatus.Invalid, BulkGoalStatus.Invalid, BulkGoalStatus.Success);
        (await world.TitlesAsync()).Values.Should().BeEquivalentTo(["Read"]);
    }

    [Fact]
    public async Task Create_SavesGoalsThatLinkHabitsAndRefusesAPastDeadlineAndAnotherAccountsHabit()
    {
        using var world = await World.CreateAsync(0);
        var own = await world.AddHabitAsync(world.User.Id);
        var other = User.Create("Other", $"other-{Guid.NewGuid():N}@example.com").Value;
        world.Db.Users.Add(other);
        await world.Db.SaveChangesAsync();
        var foreignHabit = await world.AddHabitAsync(other.Id);

        var result = await world.Handle(new BulkCreateGoalsCommand(world.User.Id,
        [
            new BulkGoalCreateItem("Linked", null, 5, "times", HabitIds: [own]),
            new BulkGoalCreateItem("Past", null, 5, "times", Deadline: Today.AddDays(-1)),
            new BulkGoalCreateItem("Foreign", null, 5, "times", HabitIds: [foreignHabit]),
            new BulkGoalCreateItem("Plain", null, 5, "times")
        ]));

        result.Results.Select(r => r.Status).Should().Equal(
            BulkGoalStatus.Success, BulkGoalStatus.Invalid, BulkGoalStatus.Invalid, BulkGoalStatus.Success);
        world.Db.ChangeTracker.Clear();
        (await world.Db.Goals.Select(g => g.Title).ToListAsync()).Should().BeEquivalentTo(["Linked", "Plain"]);
        var linked = await world.Db.Goals.Include(g => g.Habits).SingleAsync(g => g.Title == "Linked");
        linked.Habits.Select(h => h.Id).Should().Equal(own);
    }

    [Fact]
    public async Task Restore_ReportsAGoalThatIsNotDeleted()
    {
        using var world = await World.CreateAsync(2);
        var deletedId = world.Goals[0].Id;
        await world.Db.Goals.Where(g => g.Id == deletedId).ExecuteUpdateAsync(s => s.SetProperty(g => g.IsDeleted, true));

        var result = await world.Handle(new BulkRestoreGoalsCommand(world.User.Id, [world.Goals[0].Id, world.Goals[1].Id]));

        result.Results.Select(r => r.Status).Should().Equal(BulkGoalStatus.Success, BulkGoalStatus.NotFound);
    }

    private static async Task<(int Selects, int Writes, int Saves)> Run(string operation, int count)
    {
        var counter = new CountingDbCommandInterceptor();
        using var world = await World.CreateAsync(count, counter, deleted: operation == "restore");
        var ids = world.Goals.Select(g => g.Id).ToList();
        counter.Reset();
        BulkGoalsResult result = operation switch
        {
            "delete" => await world.Delete(ids),
            "restore" => await world.Handle(new BulkRestoreGoalsCommand(world.User.Id, ids)),
            "update" => await world.Handle(new BulkUpdateGoalsCommand(world.User.Id,
                ids.Select(id => new BulkGoalUpdateItem(id, Title: "Changed")).ToList())),
            _ => await world.Handle(new BulkCreateGoalsCommand(world.User.Id,
                ids.Select(_ => new BulkGoalCreateItem("New goal", null, 5, "km")).ToList()))
        };
        result.Results.Should().OnlyContain(item => item.Status == BulkGoalStatus.Success);
        return (counter.SelectCommandCount, counter.WriteCommandCount, world.Saves);
    }

    private sealed class World : IDisposable
    {
        private readonly SqliteOrbitDbContextFactory _factory;
        private readonly IMemoryCache _cache = new MemoryCache(new MemoryCacheOptions());
        private readonly IUserDateService _dates = Substitute.For<IUserDateService>();
        private readonly UnitOfWork _unit;

        private World(SqliteOrbitDbContextFactory factory, User user, List<Goal> goals)
        {
            _factory = factory;
            User = user;
            Goals = goals;
            _unit = new UnitOfWork(Db, new DatabaseConnectionSettings());
            Completion = RealGoalCompletion.Create(Db, _unit, _dates);
            _dates.GetUserTodayAsync(user.Id, Arg.Any<CancellationToken>()).Returns(Today);
            Db.SavedChanges += (_, _) => Saves++;
        }

        public OrbitDbContext Db => _factory.Context;
        public IGoalCompletionService Completion { get; }
        public User User { get; }
        public List<Goal> Goals { get; }
        public int Saves { get; private set; }

        public static async Task<World> CreateAsync(int count, CountingDbCommandInterceptor? counter = null, bool deleted = false)
        {
            var factory = new SqliteOrbitDbContextFactory(counter ?? new CountingDbCommandInterceptor());
            var user = User.Create("Goal user", $"goals-{Guid.NewGuid():N}@example.com").Value;
            factory.Context.Users.Add(user);
            var goals = Enumerable.Range(0, count).Select(index =>
                Goal.Create(new Goal.CreateGoalParams(user.Id, $"Goal {index}", 10, "km", null, null)).Value).ToList();
            if (deleted)
                goals.ForEach(goal => goal.SoftDelete());
            factory.Context.Goals.AddRange(goals);
            await factory.Context.SaveChangesAsync();
            factory.Context.ChangeTracker.Clear();
            return new World(factory, user, goals);
        }

        public async Task<Guid> AddHabitAsync(Guid userId)
        {
            var habit = Habit.Create(new HabitCreateParams(HabitSchedule.OneTime, userId, "Read", null, null, Today)).Value;
            Db.Habits.Add(habit);
            await Db.SaveChangesAsync();
            Db.ChangeTracker.Clear();
            return habit.Id;
        }

        public async Task<Guid> AddForeignGoalAsync()
        {
            var other = User.Create("Other", $"other-{Guid.NewGuid():N}@example.com").Value;
            var goal = Goal.Create(new Goal.CreateGoalParams(other.Id, "Foreign", 10, "km", null, null)).Value;
            Db.Users.Add(other);
            Db.Goals.Add(goal);
            await Db.SaveChangesAsync();
            Db.ChangeTracker.Clear();
            Saves = 0;
            return goal.Id;
        }

        public Task<BulkGoalsResult> Delete(IReadOnlyList<Guid> ids) => Handle(new BulkDeleteGoalsCommand(User.Id, ids));

        public async Task<BulkGoalsResult> Handle(BulkDeleteGoalsCommand command) =>
            (await new BulkDeleteGoalsCommandHandler(new GenericRepository<Goal>(Db), _unit, _dates, _cache)
                .Handle(command, default)).Value;

        public async Task<BulkGoalsResult> Handle(BulkRestoreGoalsCommand command) =>
            (await new BulkRestoreGoalsCommandHandler(new GenericRepository<Goal>(Db), _unit, _dates, _cache)
                .Handle(command, default)).Value;

        public async Task<BulkGoalsResult> Handle(BulkUpdateGoalsCommand command) =>
            (await new BulkUpdateGoalsCommandHandler(
                new GoalRepositories(new GenericRepository<Goal>(Db), new GenericRepository<GoalProgressLog>(Db)),
                Completion, _unit, _dates, _cache).Handle(command, default)).Value;

        public async Task<BulkGoalsResult> Handle(BulkCreateGoalsCommand command) =>
            (await new BulkCreateGoalsCommandHandler(new GenericRepository<Goal>(Db), new GenericRepository<Habit>(Db),
                _dates, RealGoalCompletion.CreateGamification(Db, _unit, _dates), Completion, _unit, _cache,
                NullLogger<BulkCreateGoalsCommandHandler>.Instance).Handle(command, default)).Value;

        public async Task<List<Guid>> DeletedIdsAsync()
        {
            Db.ChangeTracker.Clear();
            return await Db.Goals.IgnoreQueryFilters().Where(g => g.IsDeleted).Select(g => g.Id).ToListAsync();
        }

        public async Task<Dictionary<Guid, string>> TitlesAsync()
        {
            Db.ChangeTracker.Clear();
            return await Db.Goals.IgnoreQueryFilters().ToDictionaryAsync(g => g.Id, g => g.Title);
        }

        public async Task<List<Goal>> GoalsAsync()
        {
            Db.ChangeTracker.Clear();
            return await Db.Goals.IgnoreQueryFilters().AsNoTracking().ToListAsync();
        }

        public async Task<int> CompletionAwardsAsync(Guid goalId)
        {
            Db.ChangeTracker.Clear();
            return await Db.XpAwardLogs.CountAsync(a => a.Source == XpAwardSource.GoalCompleted && a.SourceId == goalId);
        }

        public void Dispose()
        {
            _cache.Dispose();
            _factory.Dispose();
        }
    }
}
