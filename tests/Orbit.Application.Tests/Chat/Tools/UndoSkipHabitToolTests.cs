using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Habits.Commands;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;

namespace Orbit.Application.Tests.Chat.Tools;

public sealed class UndoSkipHabitToolTests
{
    private static readonly DateOnly Today = new(2026, 5, 1);

    [Fact]
    public async Task Undo_DispatchesTheSharedCommandWithCallerAndSkipId()
    {
        using var pipeline = new ChatToolPipeline();
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, pipeline.User.Id, "Water", FrequencyUnit.Day, 1, Today)).Value;
        pipeline.Habits.Add(habit);
        var skipped = await pipeline.Mediator.Send(new SkipHabitCommand(pipeline.User.Id, habit.Id), CancellationToken.None);
        var args = JsonSerializer.SerializeToElement(new { habit_id = habit.Id, skip_id = skipped.Value.SkipId });

        var result = await new UndoSkipHabitTool(pipeline.Mediator).ExecuteAsync(args, pipeline.User.Id, CancellationToken.None);

        result.Success.Should().BeTrue();
        result.EntityId.Should().Be(habit.Id.ToString());
        habit.NextDueDate.Should().Be(Today);
        pipeline.SkipUndos.Should().ContainSingle().Which.IsUndone.Should().BeTrue();
        await pipeline.SkipUndoWriter.Received(1).SaveAsync(habit, Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UndoItems_RestoreEachScheduleAndNameTheFailedItem()
    {
        using var pipeline = new ChatToolPipeline();
        pipeline.UnitOfWork.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task<Result<BulkUndoSkipResult>>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task<Result<BulkUndoSkipResult>>>>()(call.Arg<CancellationToken>()));
        var habits = Enumerable.Range(0, 2).Select(index =>
            Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, pipeline.User.Id, $"Water {index}", FrequencyUnit.Day, 1, Today)).Value).ToList();
        pipeline.Habits.AddRange(habits);
        var skips = new List<Guid>();
        foreach (var habit in habits)
            skips.Add((await pipeline.Mediator.Send(new SkipHabitCommand(pipeline.User.Id, habit.Id), CancellationToken.None)).Value.SkipId);
        var unknown = Guid.NewGuid();
        var items = new[]
        {
            new { habit_id = habits[0].Id, skip_id = skips[0] },
            new { habit_id = habits[0].Id, skip_id = skips[0] },
            new { habit_id = habits[1].Id, skip_id = skips[1] },
            new { habit_id = habits[1].Id, skip_id = unknown }
        };

        var result = await new UndoSkipHabitTool(pipeline.Mediator).ExecuteAsync(
            JsonSerializer.SerializeToElement(new { items }), pipeline.User.Id, CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);
        result.EntityName.Should().Contain("Undid the skip of 3 of 4");
        habits.Should().OnlyContain(habit => habit.NextDueDate == Today);
        var payload = JsonSerializer.SerializeToElement(result.Payload);
        var failed = payload.GetProperty("failed").EnumerateArray().Should().ContainSingle().Subject;
        failed.GetProperty("habit_id").GetGuid().Should().Be(habits[1].Id);
        failed.GetProperty("error_code").GetString().Should().Be(DomainErrors.SkipNotFound.Code);
        await pipeline.SkipUndoWriter.Received(1).SaveManyAsync(
            Arg.Is<IReadOnlyList<(Habit Habit, DateTime ExpectedUpdatedAtUtc)>>(writes => writes.Count == 2), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Undo_PropagatesConflict()
    {
        using var pipeline = new ChatToolPipeline();
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, pipeline.User.Id, "Water", FrequencyUnit.Day, 1, Today)).Value;
        pipeline.Habits.Add(habit);
        var skipped = await pipeline.Mediator.Send(new SkipHabitCommand(pipeline.User.Id, habit.Id), CancellationToken.None);
        pipeline.HabitLogs.Add(habit.Log(Today.AddDays(1)).Value);
        var args = JsonSerializer.SerializeToElement(new { habit_id = habit.Id, skip_id = skipped.Value.SkipId });

        var result = await new UndoSkipHabitTool(pipeline.Mediator).ExecuteAsync(args, pipeline.User.Id, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be(DomainErrors.SkipUndoConflict.Code);
        pipeline.SkipUndos.Should().ContainSingle().Which.IsUndone.Should().BeFalse();
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"habit_id\":\"invalid\",\"skip_id\":\"invalid\"}")]
    [InlineData("{\"habit_id\":\"55555555-5555-5555-5555-555555555555\"}")]
    [InlineData("{\"habit_id\":\"55555555-5555-5555-5555-555555555555\",\"skip_id\":\"00000000-0000-0000-0000-000000000000\"}")]
    public async Task Undo_InvalidArguments_DoesNotDispatch(string json)
    {
        using var pipeline = new ChatToolPipeline();
        var result = await new UndoSkipHabitTool(pipeline.Mediator).ExecuteAsync(
            JsonDocument.Parse(json).RootElement, pipeline.User.Id, CancellationToken.None);
        result.Success.Should().BeFalse();
        await pipeline.UnitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }
}
