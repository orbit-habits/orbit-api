using System.Linq.Expressions;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Tests.Chat.Tools;

public sealed class BulkDeleteHabitsToolTests : IDisposable
{
    private readonly ChatToolPipeline _pipeline;
    private readonly IGenericRepository<Habit> _habitRepository = Substitute.For<IGenericRepository<Habit>>();
    private readonly BulkDeleteHabitsTool _tool;

    private static readonly Guid UserId = Guid.NewGuid();

    public BulkDeleteHabitsToolTests()
    {
        _pipeline = new(services => services.AddSingleton(_habitRepository));
        _tool = new BulkDeleteHabitsTool(_pipeline.Mediator, _habitRepository);
    }

    public void Dispose() => _pipeline.Dispose();

    [Fact]
    public void Metadata_IsExposed()
    {
        _tool.Name.Should().Be("bulk_delete_habits");
        _tool.GetParameterSchema().Should().NotBeNull();
    }

    [Fact]
    public async Task MissingHabitIds_ReturnsError()
    {
        var result = await Execute("{}");

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("filter or habit_ids");
    }

    [Fact]
    public async Task HabitIdsNotArray_ReturnsError()
    {
        var result = await Execute("""{"habit_ids": "x"}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("habit_ids");
    }

    [Fact]
    public async Task EmptyArray_ReturnsNoValidIdsError()
    {
        var result = await Execute("""{"habit_ids": []}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("habit_ids");
    }

    [Fact]
    public async Task AllInvalidIds_ReturnsNoValidIdsError()
    {
        var result = await Execute("""{"habit_ids": ["nope", "still-not"]}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("habit_ids");
        await _pipeline.UnitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ConflictingSelectors_ReturnsErrorBeforeLoadingTargets()
    {
        var habitId = Guid.NewGuid();

        var result = await Execute($$$"""{"habit_ids":["{{{habitId}}}"],"filter":{"all":true}}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("cannot combine");
        await _habitRepository.DidNotReceiveWithAnyArgs().FindAsync(default!, default!, default);
        await _pipeline.UnitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ValidIds_ReportsSuccessCount()
    {
        var firstHabit = CreateHabit("First");
        var secondHabit = CreateHabit("Second");
        var first = firstHabit.Id;
        var second = secondHabit.Id;
        SetupHabits(firstHabit, secondHabit);
        SetupTrackedHabits(firstHabit);

        var result = await Execute($$"""{"habit_ids": ["{{first}}", "{{second}}"]}""");

        result.Success.Should().BeTrue();
        result.EntityName.Should().Contain("Deleted 1 of 2");
        result.EntityName.Should().Contain("Partial result");
        var payload = JsonSerializer.SerializeToElement(result.Payload);
        payload.GetProperty("applied_count").GetInt32().Should().Be(1);
        payload.GetProperty("total_matched").GetInt32().Should().Be(2);
        firstHabit.IsDeleted.Should().BeTrue();
        secondHabit.IsDeleted.Should().BeFalse("it left the account between the selection and the delete");
    }

    [Fact]
    public async Task CommandFails_ReportsThatNothingWasApplied()
    {
        var habit = CreateHabit("Habit");
        SetupHabits(habit);
        _pipeline.UnitOfWork.SaveChangesAsync(Arg.Any<CancellationToken>())
            .Returns<int>(_ => throw new InvalidOperationException("Database unavailable."));

        var result = await Execute($$"""{"habit_ids": ["{{habit.Id}}"]}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Be("Bulk habit operation failed before any changes were applied.");
    }

    [Fact]
    public async Task AllFilter_DeletesEveryMatchAcrossBoundedCommands()
    {
        var habits = Enumerable.Range(1, 205).Select(index => CreateHabit($"Habit {index}")).ToArray();
        SetupHabits(habits);

        var result = await Execute("""{"filter":{"all":true}}""");

        result.EntityName.Should().Contain("Deleted 205 of 205");
        habits.Should().OnlyContain(habit => habit.IsDeleted);
        await _pipeline.Streaks.Received(3).RecalculateAsync(UserId, cancellationToken: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CompletedFilter_DeletesOnlyCompletedHabits()
    {
        var active = CreateHabit("Active");
        var completed = Habit.Create(new HabitCreateParams(HabitSchedule.OneTime,
            UserId,
            "Completed",
            null,
            null,
            new DateOnly(2026, 9, 11))).Value;
        completed.Log(new DateOnly(2026, 9, 11));
        var excludedChild = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring,
            UserId,
            "Excluded child",
            FrequencyUnit.Day,
            1,
            new DateOnly(2026, 9, 11),
            ParentHabitId: completed.Id)).Value;
        SetupHabits(active, completed, excludedChild);

        var result = await Execute("""{"filter":{"all":true,"is_completed":true}}""");

        result.Success.Should().BeTrue();
        result.EntityName.Should().Contain("Deleted 1 of 1");
        result.EntityName.Should().Contain("Skipped 0");
        result.EntityName.Should().Contain("Complete result");
        var payload = JsonSerializer.SerializeToElement(result.Payload);
        payload.GetProperty("applied_count").GetInt32().Should().Be(1);
        payload.GetProperty("total_matched").GetInt32().Should().Be(1);
        payload.GetProperty("skipped_count").GetInt32().Should().Be(0);
        payload.GetProperty("partial").GetBoolean().Should().BeFalse();
        completed.IsDeleted.Should().BeTrue();
        excludedChild.IsDeleted.Should().BeTrue("the delete of its parent cascades");
        active.IsDeleted.Should().BeFalse();
    }

    private async Task<ToolResult> Execute(string json) =>
        await _tool.ExecuteAsync(JsonDocument.Parse(json).RootElement, UserId, CancellationToken.None);

    private void SetupTrackedHabits(params Habit[] habits) =>
        _habitRepository.FindTrackedAsync(Arg.Any<Expression<Func<Habit, bool>>>(),
                Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>>(), Arg.Any<CancellationToken>())
            .Returns(call => habits.Where(call.ArgAt<Expression<Func<Habit, bool>>>(0).Compile()).ToList());

    private void SetupHabits(params Habit[] habits)
    {
        SetupTrackedHabits(habits);
        _habitRepository.FindAsync(
                Arg.Any<Expression<Func<Habit, bool>>>(),
                Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var predicate = call.ArgAt<Expression<Func<Habit, bool>>>(0).Compile();
                return habits.Where(predicate).ToList();
            });
    }

    private static Habit CreateHabit(string title) =>
        Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, UserId, title, FrequencyUnit.Day, 1, new DateOnly(2026, 9, 11))).Value;
}
