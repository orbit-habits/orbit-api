using System.Text.Json;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Habits.Commands;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.ValueObjects;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Tests.Persistence;

namespace Orbit.Infrastructure.Tests.Services;

/// <summary>The AI create tool sends at most one create command and one update command, whatever the number of items is.</summary>
public sealed class BulkCreateOneCommandTests
{
    [Fact]
    public async Task EightyItemsWithTagGoalAndParent_AreOneCreateCommandAndOneSave_AndTheSelectCountIgnoresTheItemCount()
    {
        var small = await RunLinkedItemsAsync(10);
        var large = await RunLinkedItemsAsync(80);

        large.Sent.Should().Equal(typeof(BulkCreateHabitsCommand));
        large.HabitSaves.Should().Be(1);
        small.HabitSaves.Should().Be(1);
        large.Saves.Should().Be(small.Saves);
        large.Created.Should().Be(80);
        small.Sent.Should().Equal(typeof(BulkCreateHabitsCommand));
        large.Selects.Should().Be(small.Selects);
    }

    [Fact]
    public async Task FortyReusedAndFortyNewItems_AreOneCreateCommandAndOneUpdateCommand()
    {
        using var fixture = new Fixture(reusable: 40);
        var items = fixture.Reusable.Select(habit => (object)new { habit_id = habit.Id, title = "Renamed " + habit.Title })
            .Concat(Enumerable.Range(0, 40).Select(i => (object)new { title = $"Fresh {i}", frequency_unit = "Day" })).ToArray();

        var result = await fixture.RunAsync(new { habits = items });

        result.Success.Should().BeTrue(result.Error);
        fixture.Mediator.Sent.Should().Equal(typeof(BulkCreateHabitsCommand), typeof(BulkUpdateHabitsCommand));
        using var readback = fixture.Database.CreateContext();
        var titles = await readback.Habits.Select(habit => habit.Title).ToListAsync();
        titles.Count(title => title.StartsWith("Renamed ", StringComparison.Ordinal)).Should().Be(40);
        titles.Count(title => title.StartsWith("Fresh ", StringComparison.Ordinal)).Should().Be(40);
    }

    [Fact]
    public async Task EightyItemsWithOneSubHabitEach_PassTheNodeLimit()
    {
        using var fixture = new Fixture();
        var items = Enumerable.Range(0, 80).Select(i => new
        {
            title = $"Parent {i}",
            frequency_unit = "Day",
            sub_habits = new[] { new { title = $"Child {i}" } }
        }).ToArray();

        var result = await fixture.RunAsync(new { habits = items });

        result.Success.Should().BeTrue(result.Error);
        fixture.Mediator.Sent.Should().Equal(typeof(BulkCreateHabitsCommand));
        using var readback = fixture.Database.CreateContext();
        (await readback.Habits.CountAsync(habit => habit.Id != fixture.Parent.Id)).Should().Be(160);
    }

    [Fact]
    public async Task ReusedHabitUnderANewParent_MovesUnderTheCreatedParentInTheSameCall()
    {
        using var fixture = new Fixture(reusable: 1);
        var reused = fixture.Reusable[0];

        var result = await fixture.RunAsync(new
        {
            habits = new object[]
            {
                new
                {
                    title = "New parent", frequency_unit = "Day",
                    sub_habits = new object[] { new { habit_id = reused.Id, title = "Moved" } }
                }
            }
        });

        result.Success.Should().BeTrue(result.Error);
        fixture.Mediator.Sent.Should().Equal(typeof(BulkCreateHabitsCommand), typeof(BulkUpdateHabitsCommand));
        using var readback = fixture.Database.CreateContext();
        var parent = await readback.Habits.SingleAsync(habit => habit.Title == "New parent");
        var moved = await readback.Habits.SingleAsync(habit => habit.Id == reused.Id);
        moved.ParentHabitId.Should().Be(parent.Id);
        moved.Title.Should().Be("Moved");
    }

    private static async Task<(IReadOnlyList<Type> Sent, int Selects, int Saves, int HabitSaves, int Created)> RunLinkedItemsAsync(int count)
    {
        using var fixture = new Fixture();
        var items = Enumerable.Range(0, count).Select(i => new
        {
            title = $"Linked {i}",
            frequency_unit = "Day",
            tag_ids = new[] { fixture.Tag.Id },
            goal_ids = new[] { fixture.Goal.Id },
            parent_habit_id = fixture.Parent.Id
        }).ToArray();
        fixture.Commands.Reset();
        fixture.Saves.Reset();

        var result = await fixture.RunAsync(new { habits = items });

        result.Success.Should().BeTrue(result.Error);
        using var readback = fixture.Database.CreateContext();
        var created = await readback.Habits.CountAsync(habit => habit.ParentHabitId == fixture.Parent.Id);
        return (fixture.Mediator.Sent.ToList(), fixture.Commands.SelectCommandCount, fixture.Saves.Count, fixture.Saves.HabitSaves, created);
    }

    private sealed class SaveCounter : SaveChangesInterceptor
    {
        private int _count;
        public int Count => Volatile.Read(ref _count);
        private int _habitSaves;
        public int HabitSaves => Volatile.Read(ref _habitSaves);

        public void Reset()
        {
            Interlocked.Exchange(ref _count, 0);
            Interlocked.Exchange(ref _habitSaves, 0);
        }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<Habit>().Any(entry => entry.State == EntityState.Added))
                Interlocked.Increment(ref _habitSaves);
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _count);
            return base.SavedChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class CountingMediator(IMediator inner) : IMediator
    {
        public List<Type> Sent { get; } = [];

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Sent.Add(request.GetType());
            return inner.Send(request, cancellationToken);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest
        {
            Sent.Add(typeof(TRequest));
            return inner.Send(request, cancellationToken);
        }

        public Task<object?> Send(object request, CancellationToken cancellationToken = default)
        {
            Sent.Add(request.GetType());
            return inner.Send(request, cancellationToken);
        }

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            inner.CreateStream(request, cancellationToken);

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            inner.CreateStream(request, cancellationToken);

        public Task Publish(object notification, CancellationToken cancellationToken = default) =>
            inner.Publish(notification, cancellationToken);

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => inner.Publish(notification, cancellationToken);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly BulkCreateHabitsTool _tool;
        private readonly Guid _userId;

        public Fixture(int reusable = 0)
        {
            Commands = new CountingDbCommandInterceptor();
            Saves = new SaveCounter();
            Database = new SqliteOrbitDbContextFactory(Commands, Saves);
            var db = Database.Context;
            var user = User.Create("User", "bulk-one-command@example.test").Value;
            _userId = user.Id;
            db.Users.Add(user);
            Tag = Tag.Create(_userId, "Health", "#123456").Value;
            Goal = Goal.Create(_userId, "Read", 10, "books").Value;
            Parent = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, _userId, "Parent", FrequencyUnit.Day, 1, Today)).Value;
            Reusable = Enumerable.Range(0, reusable).Select(i => Habit.Create(new HabitCreateParams(
                HabitSchedule.Recurring, _userId, $"Old {i}", FrequencyUnit.Day, 1, Today)).Value).ToList();
            db.AddRange(Tag, Goal, Parent);
            db.AddRange(Reusable);
            db.SaveChanges();
            db.ChangeTracker.Clear();

            var dates = Substitute.For<IUserDateService>();
            dates.GetUserTodayAsync(_userId, Arg.Any<CancellationToken>()).Returns(Today);
            var payGate = Substitute.For<IPayGateService>();
            payGate.CanCreateHabits(_userId, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(Orbit.Domain.Common.Result.Success());
            var unitOfWork = new UnitOfWork(db, new DatabaseConnectionSettings());
            Mediator = new CountingMediator(HabitToolCommandMediator.Create(
                new GenericRepository<Habit>(db), new GenericRepository<Tag>(db), new GenericRepository<Goal>(db),
                dates, payGate, unitOfWork, configureTransactions: false, creation: HabitCreationServices.Over(db, unitOfWork, dates)));
            _tool = new BulkCreateHabitsTool(Mediator);
        }

        private static DateOnly Today => new(2026, 4, 3);
        public CountingDbCommandInterceptor Commands { get; }
        public SaveCounter Saves { get; }
        public SqliteOrbitDbContextFactory Database { get; }
        public CountingMediator Mediator { get; }
        public Tag Tag { get; }
        public Goal Goal { get; }
        public Habit Parent { get; }
        public List<Habit> Reusable { get; }

        public Task<ToolResult> RunAsync(object arguments) =>
            _tool.ExecuteAsync(JsonSerializer.SerializeToElement(arguments), _userId, CancellationToken.None);

        public void Dispose() => Database.Dispose();
    }
}
