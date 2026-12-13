using System.Linq.Expressions;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Application.Habits.Commands;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Application.Tests.Chat.Tools;

public sealed class DeleteHabitToolTests : IDisposable
{
    private readonly ChatToolPipeline _pipeline = new();
    private readonly DeleteHabitTool _tool;

    private Guid UserId => _pipeline.User.Id;
    private static readonly DateOnly Today = new(2026, 4, 3);

    public DeleteHabitToolTests() =>
        _tool = new DeleteHabitTool(_pipeline.Mediator, _pipeline.Services.GetRequiredService<IGenericRepository<Habit>>());

    public void Dispose() => _pipeline.Dispose();

    [Fact]
    public async Task SuccessfulDelete_ReturnsSuccessAndSoftDeletesHabit()
    {
        var habit = CreateHabit("Water");
        _pipeline.Habits.Add(habit);

        var result = await Execute($$$"""{"habit_id": "{{{habit.Id}}}"}""");

        result.Success.Should().BeTrue();
        result.EntityName.Should().Be("Water");
        result.EntityId.Should().Be(habit.Id.ToString());
        habit.IsDeleted.Should().BeTrue();
    }

    [Fact]
    public async Task HabitNotFound_ReturnsError()
    {
        var id = Guid.NewGuid();
        var result = await Execute($$$"""{"habit_id": "{{{id}}}"}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("not found");
        await _pipeline.UnitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CommandFailure_ReturnsError()
    {
        var habit = CreateHabit("Water");
        _pipeline.Services.GetRequiredService<IGenericRepository<Habit>>()
            .FindOneTrackedAsync(Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(), Arg.Any<CancellationToken>()).Returns(habit, (Habit?)null);

        var result = await Execute($$$"""{"habit_id": "{{{habit.Id}}}"}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Be(ErrorMessages.HabitNotFound.Message);
    }

    [Fact]
    public async Task MissingHabitId_ReturnsError()
    {
        var result = await Execute("{}");

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("habit_id is required");
    }

    [Fact]
    public async Task InvalidGuid_ReturnsError()
    {
        var result = await Execute("""{"habit_id": "not-a-guid"}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("habit_id is required");
    }

    [Fact]
    public async Task WrongUser_CannotDeleteAnothersHabit_OwnerCan_RealContext()
    {
        var databaseName = $"DeleteHabitIsolation_{Guid.NewGuid()}";
        Guid habitId;
        Guid childId;
        Guid httpHabitId;
        Guid httpChildId;
        await using (var seed = CreateContext(databaseName))
        {
            var ownerHabit = CreateHabit("Owner-only habit");
            var child = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, UserId, "Child", FrequencyUnit.Day, 1,
                DueDate: Today, ParentHabitId: ownerHabit.Id)).Value;
            var httpHabit = CreateHabit("HTTP habit");
            var httpChild = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, UserId, "HTTP child", FrequencyUnit.Day, 1,
                DueDate: Today, ParentHabitId: httpHabit.Id)).Value;
            seed.Habits.AddRange(ownerHabit, child, httpHabit, httpChild);
            await seed.SaveChangesAsync();
            habitId = ownerHabit.Id;
            childId = child.Id;
            httpHabitId = httpHabit.Id;
            httpChildId = httpChild.Id;
        }

        await using var context = CreateContext(databaseName);
        var repo = new GenericRepository<Habit>(context);
        var work = new UnitOfWork(context, new DatabaseConnectionSettings());
        using var pipeline = new ChatToolPipeline(services => services
            .AddSingleton<IGenericRepository<Habit>>(repo).AddSingleton<IUnitOfWork>(work));
        pipeline.UserDates.GetUserTodayAsync(UserId, Arg.Any<CancellationToken>()).Returns(Today);
        var tool = new DeleteHabitTool(pipeline.Mediator, repo);

        var attackerId = Guid.NewGuid();
        var attackerResult = await tool.ExecuteAsync(ArgsFor(habitId), attackerId, CancellationToken.None);
        await context.SaveChangesAsync();

        attackerResult.Success.Should().BeFalse();
        attackerResult.Error.Should().Contain("not found");
        await using (var afterAttack = CreateContext(databaseName))
            (await afterAttack.Habits.AnyAsync(h => h.Id == habitId))
                .Should().BeTrue("a foreign user must not delete another user's habit");

        var ownerResult = await tool.ExecuteAsync(ArgsFor(habitId), UserId, CancellationToken.None);
        var httpResult = await pipeline.Mediator.Send(new DeleteHabitCommand(UserId, httpHabitId));

        ownerResult.Success.Should().BeTrue("the owner can delete their own habit");
        httpResult.IsSuccess.Should().BeTrue();
        await using (var afterOwner = CreateContext(databaseName))
        {
            var deleted = await afterOwner.Habits.IgnoreQueryFilters()
                .Where(h => h.Id == habitId || h.Id == childId).ToListAsync();
            var httpDeleted = await afterOwner.Habits.IgnoreQueryFilters()
                .Where(h => h.Id == httpHabitId || h.Id == httpChildId).ToListAsync();
            deleted.Should().HaveCount(2);
            deleted.Should().OnlyContain(h => h.IsDeleted && h.DeletedAtUtc != null);
            deleted.Select(h => h.DeletedAtUtc).Distinct().Should().ContainSingle();
            httpDeleted.Should().HaveCount(2);
            httpDeleted.Should().OnlyContain(h => h.IsDeleted && h.DeletedAtUtc != null);
            httpDeleted.Select(h => h.DeletedAtUtc).Distinct().Should().ContainSingle();
            (await afterOwner.Habits.AnyAsync(h => h.Id == habitId || h.Id == childId)).Should().BeFalse();
            (await afterOwner.Habits.AnyAsync(h => h.Id == httpHabitId || h.Id == httpChildId)).Should().BeFalse();
        }
    }

    private static JsonElement ArgsFor(Guid habitId) =>
        JsonDocument.Parse($$"""{"habit_id":"{{habitId}}"}""").RootElement;

    private static OrbitDbContext CreateContext(string databaseName) =>
        new(new DbContextOptionsBuilder<OrbitDbContext>().UseInMemoryDatabase(databaseName).Options);

    private Habit CreateHabit(string title)
    {
        return Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, UserId, title, FrequencyUnit.Day, 1, DueDate: Today)).Value;
    }

    private async Task<ToolResult> Execute(string json)
    {
        var args = JsonDocument.Parse(json).RootElement;
        return await _tool.ExecuteAsync(args, UserId, CancellationToken.None);
    }
}
