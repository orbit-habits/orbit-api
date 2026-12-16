using FluentAssertions;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Orbit.Application.Common;
using Orbit.Application.Gamification.Services;
using Orbit.Application.Goals.Services;
using Orbit.Application.Habits.Commands;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Services;

namespace Orbit.Infrastructure.Tests.Persistence;

/// <summary>
/// A per-habit bulk update that sets tags, goals, parent and start date. Every case runs the real handler, the real pay gate
/// and the real goal and gamification services over SQLite.
/// </summary>
public sealed class BulkHabitUpdateLinksTests
{
    private static readonly DateOnly Today = new(2026, 6, 1);

    [Fact]
    public async Task TagIds_EightyHabitsRunTheSelectsOfTenAndOneSave()
    {
        using var ten = await World.CreateAsync(10);
        using var eighty = await World.CreateAsync(80);
        await ten.RunAsync(ten.Habits.Select((h, i) => Item(h, tags: [ten.Tags[i % 3].Id, ten.Tags[(i + 1) % 3].Id])));
        var result = await eighty.RunAsync(eighty.Habits.Select((h, i) => Item(h, tags: [eighty.Tags[i % 3].Id, eighty.Tags[(i + 1) % 3].Id])));

        result.Value.AppliedCount.Should().Be(80);
        eighty.Saves.Should().Be(1);
        eighty.Selects.Should().Be(ten.Selects);
        var saved = await eighty.ReloadHabitsAsync();
        saved.Should().OnlyContain(h => h.Tags.Count == 2);
        saved.Single(h => h.Id == eighty.Habits[5].Id).Tags.Select(t => t.Id)
            .Should().BeEquivalentTo([eighty.Tags[2].Id, eighty.Tags[0].Id]);
    }

    [Fact]
    public async Task GoalIds_EightyHabitsRunTheSelectsOfTenAndTheSavesOfTen()
    {
        using var ten = await World.CreateAsync(10);
        using var eighty = await World.CreateAsync(80);
        await ten.RunAsync(ten.Habits.Select(h => Item(h, goals: [ten.Goals[0].Id, ten.Goals[1].Id])));
        var result = await eighty.RunAsync(eighty.Habits.Select(h => Item(h, goals: [eighty.Goals[0].Id, eighty.Goals[1].Id])));

        result.Value.AppliedCount.Should().Be(80);
        eighty.Selects.Should().Be(ten.Selects);
        eighty.Saves.Should().Be(ten.Saves);
        var saved = await eighty.ReloadHabitsAsync();
        saved.Should().OnlyContain(h => h.Goals.Count == 2);
    }

    [Fact]
    public async Task ParentHabitId_EightyHabitsMoveUnderFourParentsInOneSave()
    {
        using var ten = await World.CreateAsync(10);
        using var eighty = await World.CreateAsync(80);
        await ten.RunAsync(ten.Habits.Select(h => Item(h, parent: ten.Parents[0].Id)));
        var result = await eighty.RunAsync(eighty.Habits.Select((h, i) => Item(h, parent: eighty.Parents[i / 20].Id)));

        result.Value.AppliedCount.Should().Be(80);
        eighty.Saves.Should().Be(1);
        eighty.Selects.Should().Be(ten.Selects);
        var saved = await eighty.ReloadHabitsAsync();
        saved.Single(h => h.Id == eighty.Habits[79].Id).ParentHabitId.Should().Be(eighty.Parents[3].Id);
        saved.Count(h => h.ParentHabitId == eighty.Parents[0].Id).Should().Be(20);
    }

    [Fact]
    public async Task ClearParent_EightyChildrenBecomeTopLevelInOneSave()
    {
        using var ten = await World.CreateAsync(10, children: true);
        using var eighty = await World.CreateAsync(80, children: true);
        await ten.RunAsync(ten.Habits.Select(h => Item(h, clear: true)));
        var result = await eighty.RunAsync(eighty.Habits.Select(h => Item(h, clear: true)));

        result.Value.AppliedCount.Should().Be(80);
        eighty.Saves.Should().Be(1);
        eighty.Selects.Should().Be(ten.Selects);
        (await eighty.ReloadHabitsAsync()).Should().OnlyContain(h => h.ParentHabitId == null);
    }

    [Fact]
    public async Task StartDate_EightyHabitsEachGetTheirOwnDateInOneSave()
    {
        using var ten = await World.CreateAsync(10);
        using var eighty = await World.CreateAsync(80);
        await ten.RunAsync(ten.Habits.Select((h, i) => Item(h, changes: new(HasStartDate: true, StartDate: Today.AddDays(i + 1)))));
        var result = await eighty.RunAsync(eighty.Habits.Select((h, i) =>
            Item(h, changes: new(HasStartDate: true, StartDate: Today.AddDays(i + 1)))));

        result.Value.AppliedCount.Should().Be(80);
        eighty.Saves.Should().Be(1);
        eighty.Selects.Should().Be(ten.Selects);
        var saved = await eighty.ReloadHabitsAsync();
        saved.Single(h => h.Id == eighty.Habits[9].Id).StartDate.Should().Be(Today.AddDays(10));
        saved.Select(h => h.StartDate).Distinct().Should().HaveCount(80);
    }

    [Fact]
    public async Task EmptyLists_ClearTheTagsAndTheGoals()
    {
        using var world = await World.CreateAsync(5);
        await world.RunAsync(world.Habits.Select(h => Item(h, tags: [world.Tags[0].Id], goals: [world.Goals[0].Id])));
        var result = await world.RunAsync(world.Habits.Select(h => Item(h, tags: [], goals: [])));

        result.Value.AppliedCount.Should().Be(5);
        (await world.ReloadHabitsAsync()).Should().OnlyContain(h => h.Tags.Count == 0 && h.Goals.Count == 0);
    }

    [Fact]
    public async Task ANullListKeepsTheLinks()
    {
        using var world = await World.CreateAsync(3);
        await world.RunAsync(world.Habits.Select(h => Item(h, tags: [world.Tags[0].Id])));
        var result = await world.RunAsync(world.Habits.Select(h => Item(h, changes: new(HasTitle: true, Title: "Renamed"))));

        result.Value.AppliedCount.Should().Be(3);
        (await world.ReloadHabitsAsync()).Should().OnlyContain(h => h.Tags.Count == 1 && h.Title == "Renamed");
    }

    [Fact]
    public async Task AnotherAccountsIds_FailOnlyThatItemAndNameTheField()
    {
        using var world = await World.CreateAsync(6);
        var items = new[]
        {
            Item(world.Habits[0], tags: [world.ForeignTag.Id]),
            Item(world.Habits[1], goals: [world.ForeignGoal.Id]),
            Item(world.Habits[2], parent: world.ForeignHabit.Id),
            Item(world.Habits[3], tags: [world.Tags[0].Id]),
            Item(world.Habits[4], goals: [world.Goals[0].Id]),
            Item(world.Habits[5], parent: world.Parents[0].Id)
        };

        var result = await world.RunAsync(items);

        result.Value.AppliedCount.Should().Be(3);
        result.Value.Items!.Where(r => r.Status == BulkHabitItemStatus.Invalid)
            .Select(r => (r.Index, r.Field)).Should().BeEquivalentTo(
                [(0, (string?)"tag_ids"), (1, "goal_ids"), (2, "parent_habit_id")]);
        var saved = await world.ReloadHabitsAsync();
        saved.Single(h => h.Id == world.Habits[0].Id).Tags.Should().BeEmpty();
        saved.Single(h => h.Id == world.Habits[2].Id).ParentHabitId.Should().BeNull();
        saved.Single(h => h.Id == world.Habits[3].Id).Tags.Should().ContainSingle();
    }

    [Fact]
    public async Task Limits_AreAnInvalidResultOfThatItem()
    {
        using var world = await World.CreateAsync(24, goalCount: 11, tagCount: 6);
        var items = new List<BulkHabitItemChanges>
        {
            Item(world.Habits[0], tags: world.Tags.Select(t => t.Id).ToList()),
            Item(world.Habits[1], goals: world.Goals.Select(g => g.Id).ToList()),
            Item(world.Habits[2], tags: [world.Tags[0].Id])
        };
        items.AddRange(world.Habits.Skip(3).Select(h => Item(h, parent: world.Parents[0].Id)));

        var result = await world.RunAsync(items);

        var invalid = result.Value.Items!.Where(r => r.Status == BulkHabitItemStatus.Invalid).ToList();
        invalid.Select(r => r.Field).Should().BeEquivalentTo(["tag_ids", "goal_ids", "parent_habit_id"]);
        invalid.Single(r => r.Field == "parent_habit_id").Index.Should().Be(23);
        result.Value.AppliedCount.Should().Be(21);
        (await world.ReloadAsync()).Count(h => h.ParentHabitId == world.Parents[0].Id).Should().Be(20);
    }

    [Fact]
    public async Task ACycleInsideTheCall_FailsTheSecondItem()
    {
        using var world = await World.CreateAsync(0);
        var result = await world.RunAsync([
            Item(world.Parents[0], parent: world.Parents[1].Id),
            Item(world.Parents[1], parent: world.Parents[0].Id)]);

        result.Value.AppliedCount.Should().Be(1);
        var failed = result.Value.Items!.Single(r => r.Status == BulkHabitItemStatus.Invalid);
        failed.Index.Should().Be(1);
        failed.Field.Should().Be("parent_habit_id");
        failed.ErrorCode.Should().Be(ErrorMessages.CircularReference.Code);
        var saved = await world.ReloadAsync();
        saved.Single(h => h.Id == world.Parents[0].Id).ParentHabitId.Should().Be(world.Parents[1].Id);
        saved.Single(h => h.Id == world.Parents[1].Id).ParentHabitId.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AChildThatBecomesGeneral_IsCheckedAgainstItsFinalParent(bool clearParent)
    {
        using var world = await World.CreateAsync(2, children: true);
        var toGeneral = new BulkHabitChanges(HasIsGeneral: true, IsGeneral: true, HasFrequencyUnit: true, HasFrequencyQuantity: true);
        (await world.RunAsync([Item(world.Parents[1], changes: toGeneral)])).Value.AppliedCount.Should().Be(1);

        var result = await world.RunAsync([clearParent
            ? Item(world.Habits[0], clear: true, changes: toGeneral)
            : Item(world.Habits[0], parent: world.Parents[1].Id, changes: toGeneral)]);

        result.Value.AppliedCount.Should().Be(1);
        var saved = (await world.ReloadHabitsAsync()).Single(h => h.Id == world.Habits[0].Id);
        saved.Schedule.Should().Be(HabitSchedule.General);
        saved.ParentHabitId.Should().Be(clearParent ? null : world.Parents[1].Id);
    }

    [Fact]
    public async Task AChildThatBecomesGeneralUnderItsRecurringParent_IsInvalid()
    {
        using var world = await World.CreateAsync(2, children: true);
        var result = await world.RunAsync([
            Item(world.Habits[0], changes: new(HasIsGeneral: true, IsGeneral: true, HasFrequencyUnit: true, HasFrequencyQuantity: true)),
            Item(world.Habits[1], clear: true)]);

        result.Value.Items!.Single(r => r.Status == BulkHabitItemStatus.Invalid).ErrorCode
            .Should().Be(ErrorMessages.GeneralMismatchWithParent.Code);
        result.Value.AppliedCount.Should().Be(1);
    }

    [Fact]
    public async Task TheDepthLimitUsesTheNewPositionsOfTheCall()
    {
        using var world = await World.CreateAsync(0, maxDepth: 2);
        var result = await world.RunAsync([
            Item(world.Parents[1], parent: world.Parents[0].Id),
            Item(world.Parents[2], parent: world.Parents[1].Id)]);

        result.Value.AppliedCount.Should().Be(1);
        var failed = result.Value.Items!.Single(r => r.Status == BulkHabitItemStatus.Invalid);
        failed.Index.Should().Be(1);
        failed.ErrorCode.Should().Be(ErrorMessages.MaxDepthReached.Code);
    }

    [Fact]
    public async Task RequireAll_WritesNothingWhenOneItemFails()
    {
        using var world = await World.CreateAsync(3);
        var result = await world.RunAsync([
            Item(world.Habits[0], tags: [world.Tags[0].Id]),
            Item(world.Habits[1], tags: [world.ForeignTag.Id])], requireAll: true);

        result.IsFailure.Should().BeTrue();
        world.Saves.Should().Be(0);
        (await world.ReloadHabitsAsync()).Should().OnlyContain(h => h.Tags.Count == 0);
    }

    [Fact]
    public async Task ClearParentWithAParent_IsInvalidForThatItem()
    {
        using var world = await World.CreateAsync(2);
        var result = await world.RunAsync([
            Item(world.Habits[0], parent: world.Parents[0].Id, clear: true),
            Item(world.Habits[1], tags: [world.Tags[0].Id])]);

        result.Value.AppliedCount.Should().Be(1);
        result.Value.Items!.Single(r => r.Status == BulkHabitItemStatus.Invalid).Field.Should().Be("clear_parent");
    }

    private static BulkHabitItemChanges Item(Habit habit, IReadOnlyList<Guid>? tags = null, IReadOnlyList<Guid>? goals = null,
        Guid? parent = null, bool clear = false, BulkHabitChanges? changes = null) =>
        new(habit.Id, changes ?? new BulkHabitChanges(), tags, goals, parent, clear);

    private sealed class World : IDisposable
    {
        private readonly CountingDbCommandInterceptor _counter = new();
        private readonly SqliteOrbitDbContextFactory _factory;
        private readonly int _maxDepth;
        private OrbitDbContext Db => _factory.Context;
        internal User User { get; private set; } = null!;
        internal Habit[] Habits { get; private set; } = [];
        internal Habit[] Parents { get; private set; } = [];
        internal Habit ForeignHabit { get; private set; } = null!;
        internal Tag[] Tags { get; private set; } = [];
        internal Tag ForeignTag { get; private set; } = null!;
        internal Goal[] Goals { get; private set; } = [];
        internal Goal ForeignGoal { get; private set; } = null!;
        internal int Saves { get; private set; }
        internal int Selects => _counter.SelectCommandCount;

        private World(int maxDepth)
        {
            _maxDepth = maxDepth;
            _factory = new SqliteOrbitDbContextFactory(_counter);
        }

        internal static async Task<World> CreateAsync(int count, int maxDepth = 5, int goalCount = 3, int tagCount = 3,
            bool children = false)
        {
            var world = new World(maxDepth);
            await world.SeedAsync(count, goalCount, tagCount, children);
            return world;
        }

        private async Task SeedAsync(int count, int goalCount, int tagCount, bool children)
        {
            var db = Db;
            User = User.Create("Link user", "links@example.com").Value;
            var other = User.Create("Other user", "other@example.com").Value;
            db.Users.AddRange(User, other);
            Habit NewHabit(Guid owner, string title) => Habit.Create(new HabitCreateParams(
                HabitSchedule.Recurring, owner, title, FrequencyUnit.Day, 1, Today)).Value;
            Parents = Enumerable.Range(0, 4).Select(i => NewHabit(User.Id, $"Parent {i}")).ToArray();
            Habits = Enumerable.Range(0, count).Select(i => NewHabit(User.Id, $"Habit {i}")).ToArray();
            ForeignHabit = NewHabit(other.Id, "Foreign");
            if (children)
                foreach (var habit in Habits)
                    habit.SetParentHabitId(Parents[0].Id);
            Tags = Enumerable.Range(0, tagCount).Select(i => Tag.Create(User.Id, $"Tag {i}", "#ff0000").Value).ToArray();
            ForeignTag = Tag.Create(other.Id, "Foreign tag", "#00ff00").Value;
            Goals = Enumerable.Range(0, goalCount).Select(i => Goal.Create(User.Id, $"Goal {i}", 10, "times").Value).ToArray();
            ForeignGoal = Goal.Create(other.Id, "Foreign goal", 10, "times").Value;
            db.Habits.AddRange(Parents.Concat(Habits).Append(ForeignHabit));
            db.Tags.AddRange(Tags.Append(ForeignTag));
            db.Goals.AddRange(Goals.Append(ForeignGoal));
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
        }

        internal async Task<Orbit.Domain.Common.Result<BulkHabitMutationResult>> RunAsync(
            IEnumerable<BulkHabitItemChanges> items, bool requireAll = false)
        {
            var db = Db;
            db.ChangeTracker.Clear();
            var repository = new GenericRepository<Habit>(db);
            var dates = Substitute.For<IUserDateService>();
            dates.GetUserTodayAsync(User.Id, Arg.Any<CancellationToken>()).Returns(Today);
            dates.GetUserWeekStartDayAsync(User.Id, Arg.Any<CancellationToken>()).Returns(1);
            var configs = Substitute.For<IAppConfigService>();
            configs.GetAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(call => call.ArgAt<string>(0) == AppConfigKeys.MaxHabitDepth ? _maxDepth : call.ArgAt<int>(1));
            var payGate = new PayGateService(repository, new GenericRepository<User>(db), configs, dates,
                Substitute.For<IFeatureFlagService>());
            var unit = new UnitOfWork(db, new DatabaseConnectionSettings());
            var flags = Substitute.For<IFeatureFlagService>();
            flags.GetEnabledKeysForUserAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(new List<string>());
            var repos = new GamificationRepositories(new GenericRepository<User>(db), repository,
                new GenericRepository<HabitLog>(db), new GenericRepository<Goal>(db), new GenericRepository<UserAchievement>(db),
                new GenericRepository<Notification>(db), new GenericRepository<XpAwardLog>(db), new FoundingAchievementReader(db));
            var gamification = new GamificationService(repos, Substitute.For<IBackgroundJobClient>(), dates,
                new XpAwarder(repos.XpAwardLogRepository), unit, flags, NullLogger<GamificationService>.Instance,
                new HabitScheduleSnapshotStore(repos.HabitRepository));
            var goalService = new GoalCompletionService(repos.GoalRepository, gamification, unit, dates);
            using var cache = new MemoryCache(new MemoryCacheOptions());
            var handler = new BulkUpdateHabitsCommandHandler(repository, dates, payGate, unit, cache,
                NullLogger<BulkUpdateHabitsCommandHandler>.Instance, new GenericRepository<Tag>(db),
                new GenericRepository<Goal>(db), goalService, configs, new GenericRepository<SentReminder>(db));
            Saves = 0;
            db.SavingChanges += (_, _) => Saves++;
            _counter.Reset();
            return await handler.Handle(BulkUpdateHabitsCommand.ForItems(User.Id, items.ToList(), requireAll), default);
        }

        internal async Task<List<Habit>> ReloadAsync()
        {
            var fresh = _factory.Context;
            fresh.ChangeTracker.Clear();
            return await fresh.Habits.AsNoTracking().Include(h => h.Tags).Include(h => h.Goals)
                .Where(h => h.UserId == User.Id).ToListAsync();
        }

        internal async Task<List<Habit>> ReloadHabitsAsync()
        {
            var ids = Habits.Select(h => h.Id).ToHashSet();
            return (await ReloadAsync()).Where(h => ids.Contains(h.Id)).ToList();
        }

        public void Dispose() => _factory.Dispose();
    }
}
