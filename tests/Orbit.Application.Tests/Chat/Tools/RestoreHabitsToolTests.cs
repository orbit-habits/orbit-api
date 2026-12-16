using System.Linq.Expressions;
using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Tests.Chat.Tools;

public sealed class RestoreHabitsToolTests : IDisposable
{
    private Guid UserId => _pipeline.User.Id;
    private static readonly DateOnly Today = new(2026, 3, 20);

    private readonly ChatToolPipeline _pipeline = new();
    private readonly RestoreHabitsTool _tool;

    public RestoreHabitsToolTests()
    {
        _tool = new RestoreHabitsTool(_pipeline.Mediator);
        _pipeline.AppConfig.GetAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(500);
    }

    public void Dispose() => _pipeline.Dispose();

    [Fact]
    public void Schema_ListsHabitIdsWithTheMaximum()
    {
        var schema = JsonSerializer.SerializeToElement(_tool.GetParameterSchema());

        _tool.Name.Should().Be("restore_habits");
        var habitIds = schema.GetProperty("properties").GetProperty("habit_ids");
        habitIds.GetProperty("maxItems").GetInt32().Should().Be(100);
        schema.GetProperty("required").EnumerateArray().Select(item => item.GetString()).Should().Equal("habit_ids");
    }

    [Fact]
    public async Task EightyIds_RunOneCommandAndRestoreEveryHabit()
    {
        var habits = Enumerable.Range(0, 80).Select(index => Deleted($"Habit {index}")).ToList();
        SetupDeleted(habits);

        var result = await Execute(habits.Select(h => h.Id));

        result.Success.Should().BeTrue(result.Error);
        result.EntityName.Should().Contain("Restored 80 of 80");
        habits.Should().OnlyContain(habit => !habit.IsDeleted);
        await _pipeline.HabitRepository.Received(1).FindTrackedIgnoringFiltersAsync(
            Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>>(),
            Arg.Any<CancellationToken>());
        await _pipeline.Streaks.Received(1).RecalculateAsync(UserId, cancellationToken: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task OneHundredAndOneIds_AreRefusedWholeAndWriteNothing()
    {
        var habits = Enumerable.Range(0, 101).Select(index => Deleted($"Habit {index}")).ToList();
        SetupDeleted(habits);

        var result = await Execute(habits.Select(h => h.Id));

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("100");
        habits.Should().OnlyContain(habit => habit.IsDeleted);
        await _pipeline.UnitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"habit_ids": []}""")]
    [InlineData("""{"habit_ids": ["nope"]}""")]
    public async Task InvalidArguments_AreRefused(string json)
    {
        var result = await _tool.ExecuteAsync(JsonDocument.Parse(json).RootElement, UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("habit_ids");
    }

    [Fact]
    public async Task Check_UnknownDeletedHabit_FailsAndAKnownOneThrough()
    {
        var known = Deleted("Known");
        _pipeline.HabitRepository.FindIgnoringFiltersAsync(
                Arg.Any<Expression<Func<Habit, bool>>>(),
                Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(),
                Arg.Any<CancellationToken>())
            .Returns(call => new[] { known }.Where(call.ArgAt<Expression<Func<Habit, bool>>>(0).Compile()).ToList());

        var passes = await _tool.CheckArgumentsAsync(Arguments([known.Id]), UserId, CancellationToken.None);
        var fails = await _tool.CheckArgumentsAsync(Arguments([known.Id, Guid.NewGuid()]), UserId, CancellationToken.None);

        passes.IsSuccess.Should().BeTrue();
        fails.IsFailure.Should().BeTrue();
    }

    private Habit Deleted(string title)
    {
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring,
            UserId, title, FrequencyUnit.Day, 1, DueDate: Today)).Value;
        habit.SoftDelete(new DateTime(2026, 3, 20, 10, 0, 0, DateTimeKind.Utc));
        return habit;
    }

    private void SetupDeleted(IReadOnlyCollection<Habit> habits) =>
        _pipeline.HabitRepository.FindTrackedIgnoringFiltersAsync(
                Arg.Any<Expression<Func<Habit, bool>>>(),
                Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>>(),
                Arg.Any<CancellationToken>())
            .Returns(call => habits.Where(call.ArgAt<Expression<Func<Habit, bool>>>(0).Compile()).ToList());

    private static JsonElement Arguments(IEnumerable<Guid> ids) =>
        JsonSerializer.SerializeToElement(new { habit_ids = ids.Select(id => id.ToString()) });

    private Task<ToolResult> Execute(IEnumerable<Guid> ids) =>
        _tool.ExecuteAsync(Arguments(ids), UserId, CancellationToken.None);
}
