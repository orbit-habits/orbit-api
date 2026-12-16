using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Orbit.Application.Goals.Commands;
using Orbit.Application.Goals.Services;
using Orbit.Domain.Entities;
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

        small.Saves.Should().Be(1);
        large.Saves.Should().Be(1);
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
            new BulkGoalUpdateItem(world.Goals[0].Id, Status: Orbit.Domain.Enums.GoalStatus.Completed),
            new BulkGoalUpdateItem(world.Goals[1].Id, CurrentValue: 10m),
            new BulkGoalUpdateItem(world.Goals[2].Id, CurrentValue: 3m, Note: "Partway")
        ]));

        result.AppliedCount.Should().Be(3);
        await world.Completion.Received(1).SaveCompletedGoalsAsync(world.User.Id,
            Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Count == 2
                && ids.Contains(world.Goals[0].Id) && ids.Contains(world.Goals[1].Id)), Arg.Any<CancellationToken>());
        world.Saves.Should().Be(0);
    }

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
            _dates.GetUserTodayAsync(user.Id, Arg.Any<CancellationToken>()).Returns(Today);
            Db.SavedChanges += (_, _) => Saves++;
        }

        public OrbitDbContext Db => _factory.Context;
        public User User { get; }
        public List<Goal> Goals { get; }
        public IGoalCompletionService Completion { get; } = Substitute.For<IGoalCompletionService>();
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
                _dates, Substitute.For<IGamificationService>(), Completion, _unit, _cache,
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

        public void Dispose()
        {
            _cache.Dispose();
            _factory.Dispose();
        }
    }
}
