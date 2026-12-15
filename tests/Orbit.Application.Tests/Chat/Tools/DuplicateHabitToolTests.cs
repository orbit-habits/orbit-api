using System.Linq.Expressions;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Tests.Chat.Tools;

public sealed class DuplicateHabitToolTests : IDisposable
{
    private readonly ChatToolPipeline _pipeline = new();
    private readonly IGenericRepository<Habit> _habitRepo;
    private readonly DuplicateHabitTool _tool;

    private Guid UserId => _pipeline.User.Id;

    public DuplicateHabitToolTests()
    {
        _habitRepo = _pipeline.Services.GetRequiredService<IGenericRepository<Habit>>();
        _tool = new DuplicateHabitTool(_pipeline.Mediator, _habitRepo);
    }

    public void Dispose() => _pipeline.Dispose();

    [Fact]
    public async Task SuccessfulDuplicate_ReturnsSuccessWithNewId()
    {
        var original = HabitToolTestFactory.CreateHabit(UserId, "Read books");
        _pipeline.Habits.Add(original);

        var result = await Execute($$$"""{"habit_id": "{{{original.Id}}}"}""");

        result.Success.Should().BeTrue();
        result.EntityId.Should().Be(_pipeline.Habits.Single(habit => habit.Id != original.Id).Id.ToString());
        result.EntityName.Should().Be("Read books");
    }

    [Fact]
    public async Task SuccessfulDuplicate_WhenNewHabitCannotBeResolved_ReturnsNullEntityName()
    {
        var original = HabitToolTestFactory.CreateHabit(UserId, "Read books");
        _pipeline.Habits.Add(original);
        _habitRepo.FindOneTrackedAsync(Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(), Arg.Any<CancellationToken>()).Returns((Habit?)null);

        var result = await Execute($$$"""{"habit_id": "{{{original.Id}}}"}""");

        result.Success.Should().BeTrue();
        result.EntityId.Should().Be(_pipeline.Habits.Single(habit => habit.Id != original.Id).Id.ToString());
        result.EntityName.Should().BeNull();
    }

    [Fact]
    public async Task HabitNotFound_ReturnsError()
    {
        var result = await Execute($$$"""{"habit_id": "{{{Guid.NewGuid()}}}"}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Be(ErrorMessages.HabitNotFound.Message);
        result.EntityName.Should().BeNull();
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
    public async Task ForeignHabit_LookupRejectsCallerAndDoesNotExposeName()
    {
        var foreign = HabitToolTestFactory.CreateHabit(Guid.NewGuid(), "Private title");
        _pipeline.Habits.Add(foreign);

        var result = await Execute($$"""{"habit_id": "{{foreign.Id}}"}""");

        result.EntityName.Should().BeNull();
        _pipeline.Habits.Should().Equal(foreign);
    }

    private async Task<ToolResult> Execute(string json)
    {
        var args = JsonDocument.Parse(json).RootElement;
        return await _tool.ExecuteAsync(args, UserId, CancellationToken.None);
    }


}
