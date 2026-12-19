using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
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

public class BulkCreateNodeLimitPostgresTests
{
    [PostgresTheory]
    [InlineData(80, 1)]
    [InlineData(100, 4)]
    public async Task CreatingTheNodeLimit_SendsAsManyCommandsAsTwoHabitsOnPostgres(int roots, int childrenPerRoot)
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
            var counter = new CountingDbCommandInterceptor();
            await using var counted = new OrbitDbContext(new DbContextOptionsBuilder<OrbitDbContext>(
                (DbContextOptions<OrbitDbContext>)db.GetService<IDbContextOptions>()).AddInterceptors(counter).Options);
            var handler = new BulkCreateHabitsCommandHandler(
                new(new GenericRepository<Habit>(counted), new GenericRepository<GoogleCalendarSyncSuggestion>(counted),
                    new GenericRepository<Tag>(counted), new GenericRepository<Goal>(counted)),
                payGate, dates, new UnitOfWork(counted, new DatabaseConnectionSettings()), cache, config,
                Substitute.For<IGoalCompletionService>(), Substitute.For<IGamificationService>(),
                NullLogger<BulkCreateHabitsCommandHandler>.Instance);
            List<BulkHabitItem> Items(string prefix, int count) => Enumerable.Range(0, count).Select(index => new BulkHabitItem(
                $"{prefix} {index}", null, FrequencyUnit.Day, 1, TagIds: [tag.Id], SubHabits: Enumerable.Range(0, childrenPerRoot)
                    .Select(child => new BulkHabitItem($"Step {index}-{child}", null, null, null, TagIds: [tag.Id])).ToList())).ToList();
            (await handler.Handle(new(user.Id, Items("Warm", 2)), CancellationToken.None)).IsSuccess.Should().BeTrue();
            var twoHabits = (counter.SelectCommandCount, counter.WriteCommandCount);
            counted.ChangeTracker.Clear();
            counter.Reset();

            var result = await handler.Handle(new(user.Id, Items("Habit", roots)), CancellationToken.None);
            var nodeLimit = (counter.SelectCommandCount, counter.WriteCommandCount);

            result.IsSuccess.Should().BeTrue(result.Error);
            result.Value.AppliedCount.Should().Be(roots);
            (await db.Habits.CountAsync()).Should().Be((roots + 2) * (1 + childrenPerRoot));
            nodeLimit.Should().Be(twoHabits);
        });
    }
}
