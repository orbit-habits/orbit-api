using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Tests.Persistence;

namespace Orbit.Infrastructure.Tests.Services;

public partial class ReminderSchedulerServiceTests
{
    [Theory]
    [InlineData(50)]
    [InlineData(300)]
    public async Task Tick_DueRemindersWithOneSent_SavesOnceAndBatchesDelivery(int count)
    {
        var saves = new ReminderSaveCounter();
        using var factory = new SqliteOrbitDbContextFactory(saves);
        var db = factory.Context;
        var user = User.Create("Alex", "batch@example.com").Value;
        db.Users.Add(user);
        var habits = Enumerable.Range(0, count).Select(i => Habit.Create(new HabitCreateParams(HabitSchedule.Recurring,
            user.Id, $"Habit {i}", FrequencyUnit.Day, 1, UtcToday,
            DueTime: new TimeOnly(0, 0), ReminderEnabled: true, ReminderTimes: [0])).Value).ToArray();
        db.Habits.AddRange(habits);
        db.SentReminders.Add(SentReminder.Create(habits[0].Id, UtcToday, 0));
        await db.SaveChangesAsync();
        saves.Count = 0;
        var push = Substitute.For<IPushNotificationService>();
        await CreateService(db, push).CheckAndSendReminders(default);
        saves.Count.Should().Be(1);
        (await db.SentReminders.CountAsync()).Should().Be(count);
        await push.Received(1).TrySendManyAsync(Arg.Is<IReadOnlyList<PushDelivery>>(d => d.Count == count - 1), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Tick_ReleasesGateBeforePushDelivery()
    {
        var db = CreateSqliteDbContext();
        var user = User.Create("Alex", "gate@example.com").Value;
        db.Users.Add(user);
        db.Habits.Add(Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, user.Id, "Habit", FrequencyUnit.Day, 1,
            UtcToday, DueTime: new TimeOnly(0, 0), ReminderEnabled: true, ReminderTimes: [0])).Value);
        await db.SaveChangesAsync();
        var push = Substitute.For<IPushNotificationService>();
        var service = CreateService(db, push);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        push.TrySendManyAsync(Arg.Any<IReadOnlyList<PushDelivery>>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                if (Interlocked.Increment(ref calls) == 2) secondEntered.TrySetResult();
                entered.TrySetResult();
                await release.Task;
                return (IReadOnlySet<int>)new HashSet<int>();
            });
        var first = service.CheckAndSendReminders(default);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var second = service.CheckAndSendReminders(default);
            await secondEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            first.IsCompleted.Should().BeFalse();
            release.TrySetResult();
            await second.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { release.TrySetResult(); await first; }
    }

    [Fact]
    public async Task Tick_OneUserChanges_DoesNotReloadAnotherUsersHabits()
    {
        var reads = new CountingDbCommandInterceptor();
        using var factory = new SqliteOrbitDbContextFactory(reads);
        var db = factory.Context;
        var a = User.Create("A", "a@example.com").Value;
        var b = User.Create("B", "b@example.com").Value;
        db.Users.AddRange(a, b);
        var habits = new[] { a, b }.Select(u => Habit.Create(new HabitCreateParams(HabitSchedule.Recurring,
            u.Id, u.Name, FrequencyUnit.Day, 1, UtcToday, DueTime: new TimeOnly(0, 0),
            ReminderEnabled: true, ReminderTimes: [0])).Value).ToArray();
        db.Habits.AddRange(habits);
        await db.SaveChangesAsync();
        var service = CreateService(db, Substitute.For<IPushNotificationService>());
        await service.CheckAndSendReminders(default);
        habits[0].SoftDelete();
        await db.SaveChangesAsync();
        reads.Reset();
        await service.CheckAndSendReminders(default);
        var snapshots = reads.Commands.Where(c => c.Sql.Contains("FROM \"Habits\"", StringComparison.Ordinal)
            && c.Sql.Contains("\"Title\"", StringComparison.Ordinal)).ToArray();
        snapshots.Should().NotBeEmpty();
        snapshots.Should().OnlyContain(c => !c.Parameters.Contains(b.Id.ToString()));
    }

    private sealed class ReminderSaveCounter : SaveChangesInterceptor
    {
        internal int Count { get; set; }
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Count++;
            return ValueTask.FromResult(result);
        }
    }
}
