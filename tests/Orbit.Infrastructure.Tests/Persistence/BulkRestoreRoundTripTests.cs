using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;
using Orbit.Application.Goals.Services;
using Orbit.Application.Habits.Commands;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Tests.Persistence;

public class BulkRestoreRoundTripTests
{
    private static readonly DateOnly Today = new(2026, 6, 1);

    [Fact]
    public async Task Restore_SelectCountIsConstantAndEachRestoredHabitIsOneWrite()
    {
        var small = await Run(10);
        var large = await Run(80);

        large.Selects.Should().Be(small.Selects);
        (large.Writes - small.Writes).Should().Be(70);
    }

    private static async Task<(int Selects, int Writes)> Run(int count)
    {
        var counter = new CountingDbCommandInterceptor();
        using var factory = new SqliteOrbitDbContextFactory(counter);
        var db = factory.Context;
        var user = User.Create("Restore user", "restore@example.com").Value;
        db.Users.Add(user);
        var habits = Enumerable.Range(0, count).Select(index => Habit.Create(new HabitCreateParams(
            HabitSchedule.Recurring, user.Id, $"Habit {index}", FrequencyUnit.Day, 1, Today)).Value).ToArray();
        var deletedAt = new DateTime(2026, 6, 1, 8, 0, 0, DateTimeKind.Utc);
        foreach (var habit in habits)
            habit.SoftDelete(deletedAt);
        db.Habits.AddRange(habits);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var dates = Substitute.For<IUserDateService>();
        dates.GetUserTodayAsync(user.Id, Arg.Any<CancellationToken>()).Returns(Today);
        var payGate = Substitute.For<IPayGateService>();
        payGate.CanCreateHabits(user.Id, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(Result.Success());
        using var cache = new MemoryCache(new MemoryCacheOptions());
        counter.Reset();

        var result = await new BulkRestoreHabitsCommandHandler(new GenericRepository<Habit>(db), payGate,
                Substitute.For<IUserStreakService>(), Substitute.For<IGoalCompletionService>(),
                new UnitOfWork(db, new DatabaseConnectionSettings()), dates, cache)
            .Handle(new BulkRestoreHabitsCommand(user.Id, habits.Select(h => h.Id).ToList()), default);

        result.Value.Results.Should().OnlyContain(item => item.Status == BulkItemStatus.Success);
        return (counter.SelectCommandCount, counter.WriteCommandCount);
    }
}
