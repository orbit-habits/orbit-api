using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Orbit.Application.Behaviors;
using Orbit.Application.ChecklistTemplates.Commands;
using Orbit.Application.Common;
using Orbit.Application.Goals.Commands;
using Orbit.Application.Goals.Services;
using Orbit.Application.Habits.Commands;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Tests.Persistence;

namespace Orbit.Infrastructure.Tests.Behaviors;

public sealed class BulkCommandIdempotencyTests : IDisposable
{
    private static readonly DateOnly Today = new(2026, 6, 1);
    private readonly SqliteOrbitDbContextFactory _factory = new();
    private readonly RequestContext _context;
    private readonly ServiceProvider _services;
    private readonly User _user = User.Create("Retry user", $"retry-{Guid.NewGuid():N}@example.com").Value;

    public BulkCommandIdempotencyTests()
    {
        _context = new RequestContext(_user.Id);
        var dates = Substitute.For<IUserDateService>();
        dates.GetUserTodayAsync(_user.Id, Arg.Any<CancellationToken>()).Returns(Today);
        var payGate = Substitute.For<IPayGateService>();
        payGate.CanCreateHabits(_user.Id, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(Result.Success());
        var config = Substitute.For<IAppConfigService>();
        config.GetAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(call => call.ArgAt<int>(1));
        _services = new ServiceCollection()
            .AddLogging()
            .AddMediatR(config =>
            {
                config.RegisterServicesFromAssemblyContaining<BulkDeleteGoalsCommand>();
                config.AddOpenBehavior(typeof(IdempotencyBehavior<,>));
            })
            .AddSingleton(_factory.Context)
            .AddSingleton(typeof(IGenericRepository<>), typeof(GenericRepository<>))
            .AddSingleton<IUnitOfWork>(new UnitOfWork(_factory.Context, new DatabaseConnectionSettings()))
            .AddSingleton<IMemoryCache>(new MemoryCache(new MemoryCacheOptions()))
            .AddSingleton<IIdempotencyContext>(_context)
            .AddSingleton<IIdempotencyStore>(new IdempotencyStore(_factory.Context))
            .AddSingleton(dates)
            .AddSingleton(payGate)
            .AddSingleton<IGamificationService>(Substitute.For<IGamificationService>())
            .AddSingleton<GoalRepositories>(provider => new GoalRepositories(
                provider.GetRequiredService<IGenericRepository<Goal>>(), provider.GetRequiredService<IGenericRepository<GoalProgressLog>>()))
            .AddSingleton<IGoalCompletionService, GoalCompletionService>()
            .AddSingleton<BulkCreateHabitsRepositories>()
            .AddSingleton(config)
            .BuildServiceProvider();
    }

    public void Dispose()
    {
        _services.Dispose();
        _factory.Dispose();
    }

    [Fact]
    public async Task BulkUpdateGoals_RetryWithTheSameKeyWritesOneProgressLogPerItem()
    {
        var goal = await SeedAsync(db => Goal.Create(new Goal.CreateGoalParams(_user.Id, "Run", 100, "km", null, null)).Value);
        var command = new BulkUpdateGoalsCommand(_user.Id, [new BulkGoalUpdateItem(goal.Id, CurrentValue: 10)]);

        await Send(command);
        _context.NewRequest();
        await Send(command);

        (await _factory.Context.GoalProgressLogs.AsNoTracking().CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task BulkUpdateGoals_OtherItemsWithTheSameKeyStillRun()
    {
        var goal = await SeedAsync(db => Goal.Create(new Goal.CreateGoalParams(_user.Id, "Run", 100, "km", null, null)).Value);

        await Send(new BulkUpdateGoalsCommand(_user.Id, [new BulkGoalUpdateItem(goal.Id, CurrentValue: 10)]));
        _context.NewRequest();
        await Send(new BulkUpdateGoalsCommand(_user.Id, [new BulkGoalUpdateItem(goal.Id, CurrentValue: 20)]));

        (await _factory.Context.GoalProgressLogs.AsNoTracking().CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task BulkCreateChecklistTemplates_RetryWithTheSameKeyCreatesEachTemplateOnce()
    {
        await SeedAsync<object>(db => null);
        var command = new BulkCreateChecklistTemplatesCommand(_user.Id, [new BulkTemplateCreateItem("Morning", ["Water"])]);

        await Send(command);
        _context.NewRequest();
        await Send(command);

        (await _factory.Context.ChecklistTemplates.AsNoTracking().CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task BulkDuplicateHabits_RetryWithTheSameKeyCopiesEachHabitOnce()
    {
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, _user.Id, "Read", FrequencyUnit.Day, 1, Today)).Value;
        await SeedAsync(db => habit);
        var command = new BulkDuplicateHabitsCommand(_user.Id, [new BulkDuplicateItem(habit.Id)]);

        await Send(command);
        _context.NewRequest();
        await Send(command);

        (await _factory.Context.Habits.AsNoTracking().CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task BulkCreateHabits_RetryWithTheSameKeyCreatesEachHabitOnceAndAnswersTheSameIds()
    {
        await SeedAsync<object>(db => null);
        var command = new BulkCreateHabitsCommand(_user.Id, [.. new[] { "Read", "Walk" }
            .Select(title => new BulkHabitItem(title, null, FrequencyUnit.Day, 1, DueDate: Today))]);
        var mediator = _services.GetRequiredService<IMediator>();

        var first = await mediator.Send(command);
        _context.NewRequest();
        var second = await mediator.Send(command);

        first.IsSuccess.Should().BeTrue(first.Error);
        second.Value.Results.Select(item => item.HabitId).Should().Equal(first.Value.Results.Select(item => item.HabitId));
        (await _factory.Context.Habits.AsNoTracking().CountAsync()).Should().Be(2);
    }

    private async Task Send<T>(IRequest<T> command) =>
        (await _services.GetRequiredService<IMediator>().Send(command)).Should().NotBeNull();

    private async Task<TEntity> SeedAsync<TEntity>(Func<OrbitDbContext, TEntity?> build) where TEntity : class
    {
        var db = _factory.Context;
        db.Users.Add(_user);
        var entity = build(db);
        if (entity is not null)
            db.Add(entity);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return entity!;
    }

    private sealed class RequestContext(Guid userId) : IIdempotencyContext
    {
        private readonly Dictionary<string, int> _ordinals = new(StringComparer.Ordinal);

        public bool TryGetRequestKey(out Guid resolvedUserId, out string idempotencyKey)
        {
            resolvedUserId = userId;
            idempotencyKey = "retry-key";
            return true;
        }

        public int NextRequestOrdinal(string requestType)
        {
            _ordinals.TryGetValue(requestType, out var ordinal);
            _ordinals[requestType] = ordinal + 1;
            return ordinal;
        }

        public void NewRequest() => _ordinals.Clear();
    }
}
