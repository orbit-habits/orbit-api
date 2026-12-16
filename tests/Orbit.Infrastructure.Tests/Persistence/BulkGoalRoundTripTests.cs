using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;
using Orbit.Application.Goals.Commands;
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
        BulkGoalsResult result = operation == "delete"
            ? await world.Delete(ids)
            : await world.Handle(new BulkRestoreGoalsCommand(world.User.Id, ids));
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
