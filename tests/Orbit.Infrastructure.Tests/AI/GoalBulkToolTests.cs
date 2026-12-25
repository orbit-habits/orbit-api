using System.Runtime.CompilerServices;
using System.Text.Json;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Tools;
using Orbit.Infrastructure.Services;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Goals.Commands;
using Orbit.Application.Goals.Services;
using Orbit.Domain.Entities;
using Orbit.Application.Gamification.Services;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Tests.Persistence;

namespace Orbit.Infrastructure.Tests.AI;

public class GoalBulkToolTests
{
    [Theory]
    [InlineData(typeof(CreateGoalTool))]
    [InlineData(typeof(UpdateGoalTool))]
    [InlineData(typeof(UpdateGoalProgressTool))]
    [InlineData(typeof(UpdateGoalStatusTool))]
    [InlineData(typeof(DeleteGoalTool))]
    public void GoalTool_DeclaresItemsWithAMaximumOfOneHundred(Type toolType)
    {
        var schema = JsonSerializer.SerializeToElement(((IAiTool)RuntimeHelpers.GetUninitializedObject(toolType)).GetParameterSchema());

        var items = schema.GetProperty("properties").GetProperty("items");
        items.GetProperty("maxItems").GetInt32().Should().Be(100);
    }

    [Fact]
    public void ReorderGoalsTool_DeclaresAMaximumOfOneHundredPositions()
    {
        var schema = JsonSerializer.SerializeToElement(((IAiTool)RuntimeHelpers.GetUninitializedObject(typeof(ReorderGoalsTool))).GetParameterSchema());

        schema.GetProperty("properties").GetProperty("positions").GetProperty("maxItems").GetInt32().Should().Be(100);
    }

    [Fact]
    public async Task ReorderGoalsTool_RefusesMoreThanOneHundredPositionsWhole()
    {
        using var host = await Host.CreateAsync(1);
        var positions = Enumerable.Range(0, 101).Select(index => $"{{\"goal_id\":\"{Guid.NewGuid()}\",\"position\":{index}}}");

        var result = await host.Reorder.ExecuteAsync(Json($"{{\"positions\":[{string.Join(",", positions)}]}}"), host.User.Id, default);

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("100");
    }

    [Fact]
    public async Task DeleteGoalTool_DeletesManyGoalsFromOneItemsCall()
    {
        using var host = await Host.CreateAsync(3);
        var ids = host.Goals.Select(g => $"{{\"goal_id\":\"{g.Id}\"}}");

        var result = await host.Delete.ExecuteAsync(Json($"{{\"items\":[{string.Join(",", ids)}]}}"), host.User.Id, default);

        result.Success.Should().BeTrue();
        result.EntityName.Should().Be("3 goals");
        host.Db.ChangeTracker.Clear();
        (await host.Db.Goals.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task UpdateGoalStatusTool_AppliesAStatusToEachItem()
    {
        using var host = await Host.CreateAsync(2);
        var args = Json($"{{\"items\":[{{\"goal_id\":\"{host.Goals[0].Id}\",\"status\":\"Abandoned\"}},{{\"goal_id\":\"{host.Goals[1].Id}\",\"status\":\"Abandoned\"}}]}}");

        var result = await host.Status.ExecuteAsync(args, host.User.Id, default);

        result.Success.Should().BeTrue();
        host.Db.ChangeTracker.Clear();
        (await host.Db.Goals.Select(g => g.Status).ToListAsync()).Should().OnlyContain(status => status == GoalStatus.Abandoned);
    }

    [Fact]
    public async Task GoalTool_RefusesItemsWithTheSingleArguments()
    {
        using var host = await Host.CreateAsync(1);
        var args = Json($"{{\"goal_id\":\"{host.Goals[0].Id}\",\"items\":[{{\"goal_id\":\"{host.Goals[0].Id}\"}}]}}");

        var result = await host.Delete.ExecuteAsync(args, host.User.Id, default);

        result.Success.Should().BeFalse();
        host.Db.ChangeTracker.Clear();
        (await host.Db.Goals.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task GoalTool_RefusesOneHundredAndOneItemsWhole()
    {
        using var host = await Host.CreateAsync(1);
        var items = Enumerable.Range(0, 101).Select(_ => $"{{\"goal_id\":\"{host.Goals[0].Id}\"}}");

        var result = await host.Delete.ExecuteAsync(Json($"{{\"items\":[{string.Join(",", items)}]}}"), host.User.Id, default);

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("100");
        host.Db.ChangeTracker.Clear();
        (await host.Db.Goals.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task CreateGoalTool_CreatesEachItemAndLinksTheHabitOfOne()
    {
        using var host = await Host.CreateAsync(0);
        var habit = await host.AddHabitAsync();
        var args = Json($"{{\"items\":[{{\"title\":\"Read\",\"target_value\":12,\"unit\":\"books\",\"goal_type\":\"Streak\",\"habit_ids\":[\"{habit}\"]}},{{\"title\":\"Run\",\"target_value\":5,\"unit\":\"km\"}}]}}");

        var result = await host.Create.ExecuteAsync(args, host.User.Id, default);

        result.Success.Should().BeTrue();
        host.Db.ChangeTracker.Clear();
        var goals = await host.Db.Goals.Include(g => g.Habits).ToListAsync();
        goals.Should().HaveCount(2);
        var read = goals.Single(g => g.Title == "Read");
        read.Type.Should().Be(GoalType.Streak);
        read.TargetValue.Should().Be(12);
        read.Habits.Select(h => h.Id).Should().Equal(habit);
        goals.Single(g => g.Title == "Run").Habits.Should().BeEmpty();
    }

    [Fact]
    public async Task UpdateGoalTool_AppliesAFieldAndClearsTheDescriptionOfEachItem()
    {
        using var host = await Host.CreateAsync(2);
        host.Db.Goals.Where(g => g.Id == host.Goals[1].Id).ExecuteUpdate(s => s.SetProperty(g => g.Description, "Old"));
        var args = Json($"{{\"items\":[{{\"goal_id\":\"{host.Goals[0].Id}\",\"title\":\"Renamed\"}},{{\"goal_id\":\"{host.Goals[1].Id}\",\"clear_fields\":[\"description\"]}}]}}");

        var result = await host.Update.ExecuteAsync(args, host.User.Id, default);

        result.Success.Should().BeTrue();
        host.Db.ChangeTracker.Clear();
        var goals = await host.Db.Goals.ToDictionaryAsync(g => g.Id);
        goals[host.Goals[0].Id].Title.Should().Be("Renamed");
        goals[host.Goals[1].Id].Description.Should().BeNull();
    }

    [Fact]
    public async Task UpdateGoalProgressTool_SavesTheValueAndTheNoteOfEachItem()
    {
        using var host = await Host.CreateAsync(2);
        var args = Json($"{{\"items\":[{{\"goal_id\":\"{host.Goals[0].Id}\",\"current_value\":4,\"note\":\"Easy\"}},{{\"goal_id\":\"{host.Goals[1].Id}\",\"current_value\":10}}]}}");

        var result = await host.Progress.ExecuteAsync(args, host.User.Id, default);

        result.Success.Should().BeTrue();
        host.Db.ChangeTracker.Clear();
        var goals = await host.Db.Goals.ToDictionaryAsync(g => g.Id);
        goals[host.Goals[0].Id].CurrentValue.Should().Be(4);
        goals[host.Goals[1].Id].Status.Should().Be(GoalStatus.Completed);
        (await host.Db.GoalProgressLogs.SingleAsync(l => l.GoalId == host.Goals[0].Id)).Note.Should().Be("Easy");
        (await host.Db.XpAwardLogs.CountAsync(a => a.SourceId == host.Goals[1].Id)).Should().Be(1);
    }

    [Fact]
    public async Task UpdateGoalStatusTool_CompletesAGoalThroughTheRealCompletionService()
    {
        using var host = await Host.CreateAsync(1);

        var result = await host.Status.ExecuteAsync(
            Json($"{{\"items\":[{{\"goal_id\":\"{host.Goals[0].Id}\",\"status\":\"Completed\"}}]}}"), host.User.Id, default);

        result.Success.Should().BeTrue();
        host.Db.ChangeTracker.Clear();
        (await host.Db.Goals.SingleAsync()).Status.Should().Be(GoalStatus.Completed);
        (await host.Db.XpAwardLogs.CountAsync(a => a.SourceId == host.Goals[0].Id)).Should().Be(1);
    }

    [Theory]
    [InlineData("create_goal", "habit_ids", "[]")]
    [InlineData("create_goal", "target_value", "5")]
    [InlineData("update_goal", "deadline", "\"2026-07-01\"")]
    [InlineData("update_goal_progress", "note", "\"Top level\"")]
    [InlineData("update_goal_status", "status", "\"Completed\"")]
    public async Task GoalTool_RefusesAnyTopLevelSingleArgumentBesideItems(string tool, string key, string value)
    {
        using var host = await Host.CreateAsync(1);
        var item = tool == "create_goal" ? "{\"title\":\"A\"}" : $"{{\"goal_id\":\"{host.Goals[0].Id}\",\"status\":\"Abandoned\",\"current_value\":1,\"title\":\"B\"}}";
        var args = Json($"{{\"{key}\":{value},\"items\":[{item}]}}");

        var result = await host.Tool(tool).ExecuteAsync(args, host.User.Id, default);

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("never both");
        host.Db.ChangeTracker.Clear();
        (await host.Db.Goals.CountAsync()).Should().Be(1);
        (await host.Db.Goals.SingleAsync()).Status.Should().Be(GoalStatus.Active);
    }

    [Fact]
    public async Task CheckArguments_RefusesItemsOfADeletedGoalAnotherUsersGoalAndAPastDeadline()
    {
        using var host = await Host.CreateAsync(2);
        host.Db.Goals.Where(g => g.Id == host.Goals[1].Id).ExecuteUpdate(s => s.SetProperty(g => g.IsDeleted, true));
        var foreign = Guid.NewGuid();
        var deleted = Json($"{{\"items\":[{{\"goal_id\":\"{host.Goals[0].Id}\"}},{{\"goal_id\":\"{host.Goals[1].Id}\"}}]}}");
        var missing = Json($"{{\"items\":[{{\"goal_id\":\"{foreign}\",\"status\":\"Completed\"}}]}}");
        var past = Json("{\"items\":[{\"title\":\"Read\",\"deadline\":\"2020-01-01\"}]}");
        var badUpdate = Json($"{{\"items\":[{{\"goal_id\":\"{host.Goals[0].Id}\",\"unit\":\"{new string('u', 51)}\"}}]}}");

        (await host.Delete.CheckArgumentsAsync(deleted, host.User.Id, default)).IsFailure.Should().BeTrue();
        (await host.Status.CheckArgumentsAsync(missing, host.User.Id, default)).IsFailure.Should().BeTrue();
        (await host.Create.CheckArgumentsAsync(past, host.User.Id, default)).IsFailure.Should().BeTrue();
        (await host.Update.CheckArgumentsAsync(badUpdate, host.User.Id, default)).IsFailure.Should().BeTrue();
        var fine = Json($"{{\"items\":[{{\"goal_id\":\"{host.Goals[0].Id}\"}}]}}");
        (await host.Delete.CheckArgumentsAsync(fine, host.User.Id, default)).IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task Previewer_NamesEachGoalOfAnItemsCallSoTheHeldWriteHasACard()
    {
        using var host = await Host.CreateAsync(3);
        var previewer = host.Previewer();
        var ids = host.Goals.Select(g => g.Id).ToList();
        var delete = Json($"{{\"items\":[{string.Join(",", ids.Select(id => $"{{\"goal_id\":\"{id}\"}}"))}]}}");
        var update = Json($"{{\"items\":[{{\"goal_id\":\"{ids[0]}\",\"title\":\"New\"}},{{\"goal_id\":\"{ids[1]}\",\"title\":\"New 2\"}}]}}");
        var status = Json($"{{\"items\":[{{\"goal_id\":\"{ids[0]}\",\"status\":\"Abandoned\"}}]}}");
        var create = Json("{\"items\":[{\"title\":\"A\"},{\"title\":\"B\"}]}");

        var deleted = (await previewer.PreviewAsync(host.User.Id, "delete_goal", delete)).Value!;
        var updated = (await previewer.PreviewAsync(host.User.Id, "update_goal", update)).Value!;
        var changed = (await previewer.PreviewAsync(host.User.Id, "update_goal_status", status)).Value!;
        var created = (await previewer.PreviewAsync(host.User.Id, "create_goal", create)).Value!;

        deleted.Items!.Select(i => i.EntityName).Should().BeEquivalentTo(host.Goals.Select(g => g.Title));
        updated.Items!.Select(i => i.EntityName).Should().Equal("Goal 0", "Goal 1");
        updated.Items![0].Fields.Should().Contain(f => f.Field == "title" && f.OldValue == "Goal 0" && f.NewValue == "New");
        changed.Items!.Should().ContainSingle().Which.EntityName.Should().Be("Goal 0");
        created.Items!.Select(i => i.ItemId).Should().Equal("0", "1");
        updated.Items!.Select(i => i.StateFingerprint).Distinct().Should().HaveCount(2);
    }

    [Fact]
    public async Task Previewer_RefusesAnItemsCallThatNamesAGoalTheUserDoesNotOwn()
    {
        using var host = await Host.CreateAsync(1);

        var result = await host.Previewer().PreviewAsync(host.User.Id, "update_goal_status",
            Json($"{{\"items\":[{{\"goal_id\":\"{Guid.NewGuid()}\",\"status\":\"Abandoned\"}}]}}"));

        result.Value.Should().BeNull();
    }

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    private sealed class Host : IDisposable
    {
        private readonly SqliteOrbitDbContextFactory _factory = new(new CountingDbCommandInterceptor());
        private readonly ServiceProvider _services;

        private Host(User user, List<Goal> goals)
        {
            User = user;
            Goals = goals;
            var dates = Substitute.For<IUserDateService>();
            dates.GetUserTodayAsync(user.Id, Arg.Any<CancellationToken>()).Returns(new DateOnly(2026, 6, 1));
            _services = new ServiceCollection()
                .AddLogging()
                .AddMediatR(config => config.RegisterServicesFromAssemblyContaining<BulkDeleteGoalsCommand>())
                .AddSingleton(_factory.Context)
                .AddSingleton(typeof(IGenericRepository<>), typeof(GenericRepository<>))
                .AddSingleton<IUnitOfWork>(new UnitOfWork(_factory.Context, new DatabaseConnectionSettings()))
                .AddSingleton<IMemoryCache>(new MemoryCache(new MemoryCacheOptions()))
                .AddSingleton(dates)
                .AddSingleton<GoalRepositories>(provider => new GoalRepositories(
                    provider.GetRequiredService<IGenericRepository<Goal>>(), provider.GetRequiredService<IGenericRepository<GoalProgressLog>>()))
                .AddSingleton<IGamificationService>(provider => RealGoalCompletion.CreateGamification(
                    _factory.Context, provider.GetRequiredService<IUnitOfWork>(), provider.GetRequiredService<IUserDateService>()))
                .AddSingleton<IGoalCompletionService, GoalCompletionService>()
                .BuildServiceProvider();
            var mediator = _services.GetRequiredService<IMediator>();
            var goalRepository = _services.GetRequiredService<IGenericRepository<Goal>>();
            Delete = new DeleteGoalTool(mediator);
            Reorder = new ReorderGoalsTool(mediator);
            Status = new UpdateGoalStatusTool(goalRepository, mediator);
            Create = new CreateGoalTool(mediator);
            Update = new UpdateGoalTool(goalRepository, mediator);
            Progress = new UpdateGoalProgressTool(goalRepository, mediator);
            Dates = dates;
        }

        public OrbitDbContext Db => _factory.Context;
        public User User { get; }
        public List<Goal> Goals { get; }
        public DeleteGoalTool Delete { get; }
        public ReorderGoalsTool Reorder { get; }
        public UpdateGoalStatusTool Status { get; }
        public CreateGoalTool Create { get; }
        public UpdateGoalTool Update { get; }
        public UpdateGoalProgressTool Progress { get; }
        public IUserDateService Dates { get; }

        public IPendingOperationChangePreviewer Previewer() => new PendingOperationChangePreviewer(
            new GenericRepository<Habit>(Db), new GenericRepository<Goal>(Db), new GenericRepository<Tag>(Db), Dates,
            new AiToolRegistry([Create, Update, Progress, Status, Delete]), new DestructiveOperationPreviewer(Db));

        public IAiTool Tool(string name) => name switch
        {
            "create_goal" => Create,
            "update_goal" => Update,
            "update_goal_progress" => Progress,
            "update_goal_status" => Status,
            _ => Delete
        };

        public async Task<Guid> AddHabitAsync()
        {
            var habit = Habit.Create(new HabitCreateParams(HabitSchedule.OneTime, User.Id, "Read", null, null, new DateOnly(2026, 6, 1))).Value;
            Db.Habits.Add(habit);
            await Db.SaveChangesAsync();
            Db.ChangeTracker.Clear();
            return habit.Id;
        }

        public static async Task<Host> CreateAsync(int count)
        {
            var user = User.Create("Tool user", $"tool-{Guid.NewGuid():N}@example.com").Value;
            var goals = Enumerable.Range(0, count).Select(index =>
                Goal.Create(new Goal.CreateGoalParams(user.Id, $"Goal {index}", 10, "km", null, null)).Value).ToList();
            var host = new Host(user, goals);
            host.Db.Users.Add(user);
            host.Db.Goals.AddRange(goals);
            await host.Db.SaveChangesAsync();
            host.Db.ChangeTracker.Clear();
            return host;
        }

        public void Dispose()
        {
            _services.Dispose();
            _factory.Dispose();
        }
    }
}
