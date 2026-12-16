using System.Text.Json;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Goals.Commands;
using Orbit.Application.Goals.Services;
using Orbit.Domain.Entities;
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
        var schema = JsonSerializer.SerializeToElement(StrictChatToolSchemaTests.CreateTool(toolType).GetParameterSchema());

        var items = schema.GetProperty("properties").GetProperty("items");
        items.GetProperty("maxItems").GetInt32().Should().Be(100);
    }

    [Fact]
    public void ReorderGoalsTool_DeclaresAMaximumOfOneHundredPositions()
    {
        var schema = JsonSerializer.SerializeToElement(StrictChatToolSchemaTests.CreateTool(typeof(ReorderGoalsTool)).GetParameterSchema());

        schema.GetProperty("properties").GetProperty("positions").GetProperty("maxItems").GetInt32().Should().Be(100);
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
                .AddSingleton(Substitute.For<IGoalCompletionService>())
                .BuildServiceProvider();
            var mediator = _services.GetRequiredService<IMediator>();
            var goalRepository = _services.GetRequiredService<IGenericRepository<Goal>>();
            Delete = new DeleteGoalTool(mediator);
            Status = new UpdateGoalStatusTool(goalRepository, mediator);
        }

        public OrbitDbContext Db => _factory.Context;
        public User User { get; }
        public List<Goal> Goals { get; }
        public DeleteGoalTool Delete { get; }
        public UpdateGoalStatusTool Status { get; }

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
