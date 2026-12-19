using System.Diagnostics;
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
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Tests.Persistence;

/// <summary>
/// A wall-clock budget shares no processor with the parallel collections: xUnit runs this one after all of them.
/// </summary>
[CollectionDefinition("Bulk create budget", DisableParallelization = true)]
public class BulkCreateBudgetCollection;

[Collection("Bulk create budget")]
public class BulkCreateNodeLimitPostgresTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static readonly TimeSpan SaveBudget = TimeSpan.FromSeconds(2);

    [PostgresTheory]
    [Trait("Category", "Performance")]
    [InlineData(80, 1)]
    [InlineData(100, 4)]
    public async Task CreatingTheNodeLimit_WritesInOneCommandWithinTheBudgetOnPostgres(int roots, int childrenPerRoot)
    {
        await PostgresTestDatabase.WithDatabase(async db =>
        {
            var user = User.Create("Bulk", "bulk-node-limit@example.test").Value;
            db.Users.Add(user);
            await db.SaveChangesAsync();
            var tag = Tag.Create(user.Id, "Health", "#123456").Value;
            db.Tags.Add(tag);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            var dates = Substitute.For<IUserDateService>();
            dates.GetUserTodayAsync(user.Id, Arg.Any<CancellationToken>()).Returns(new DateOnly(2026, 4, 3));
            var payGate = Substitute.For<IPayGateService>();
            payGate.CanCreateHabits(user.Id, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(Result.Success());
            var config = Substitute.For<IAppConfigService>();
            config.GetAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(call => call.ArgAt<int>(1));
            using var cache = new MemoryCache(new MemoryCacheOptions());
            var handler = new BulkCreateHabitsCommandHandler(
                new(new GenericRepository<Habit>(db), new GenericRepository<GoogleCalendarSyncSuggestion>(db),
                    new GenericRepository<Tag>(db), new GenericRepository<Goal>(db)),
                payGate, dates, new UnitOfWork(db, new DatabaseConnectionSettings()), cache, config,
                Substitute.For<IGoalCompletionService>(), Substitute.For<IGamificationService>(),
                NullLogger<BulkCreateHabitsCommandHandler>.Instance);
            List<BulkHabitItem> Items(string prefix, int count) => Enumerable.Range(0, count).Select(index => new BulkHabitItem(
                $"{prefix} {index}", null, FrequencyUnit.Day, 1, TagIds: [tag.Id], SubHabits: Enumerable.Range(0, childrenPerRoot)
                    .Select(child => new BulkHabitItem($"Step {index}-{child}", null, null, null, TagIds: [tag.Id])).ToList())).ToList();
            (await handler.Handle(new(user.Id, Items("Warm", 2)), CancellationToken.None)).IsSuccess.Should().BeTrue();

            var clock = Stopwatch.StartNew();
            var result = await handler.Handle(new(user.Id, Items("Habit", roots)), CancellationToken.None);
            clock.Stop();

            output.WriteLine($"nodes={roots * (1 + childrenPerRoot)} elapsed_ms={clock.ElapsedMilliseconds}");
            result.IsSuccess.Should().BeTrue(result.Error);
            result.Value.AppliedCount.Should().Be(roots);
            (await db.Habits.CountAsync()).Should().Be((roots + 2) * (1 + childrenPerRoot));
            clock.Elapsed.Should().BeLessThan(SaveBudget);
        });
    }
}
