using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Application.Habits.Commands;
using Orbit.Application.Goals.Services;
using Orbit.Application.Habits.Validators;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Microsoft.Extensions.DependencyInjection;

namespace Orbit.Application.Tests.Chat.Tools;

public sealed class HabitItemsToolTests : IDisposable
{
    private readonly ChatToolPipeline _pipeline = new();

    public void Dispose() => _pipeline.Dispose();

    [Fact]
    public void Schemas_OfferItemsWithTheMaximumAndKeepTheSingleArguments()
    {
        var schemas = new object[]
        {
            new UnlogHabitTool(null!, null!, null!, null!, null!, null!, _pipeline.Mediator).GetParameterSchema(),
            new UndoSkipHabitTool(_pipeline.Mediator).GetParameterSchema()
        }.Select(schema => JsonSerializer.SerializeToElement(schema).GetProperty("properties")).ToList();

        schemas.Select(properties => properties.GetProperty("items").GetProperty("maxItems").GetInt32()).Should().OnlyContain(max => max == 100);
        schemas.Select(properties => properties.GetProperty("habit_id").GetProperty("type").GetString()).Should().OnlyContain(type => type == "string");
    }

    [Theory]
    [InlineData(101, "100")]
    [InlineData(0, "non-empty")]
    public async Task Items_OutsideTheLimits_AreRefusedWholeWithoutAWrite(int count, string message)
    {
        var items = Enumerable.Range(0, count).Select(index => new { habit_id = Guid.NewGuid(), skip_id = Guid.NewGuid() });
        var args = JsonSerializer.SerializeToElement(new { items });

        var result = await new UndoSkipHabitTool(_pipeline.Mediator).ExecuteAsync(args, _pipeline.User.Id, default);

        result.Success.Should().BeFalse();
        result.Error.Should().Contain(message);
        await _pipeline.UnitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Items_BesideTheSingleArguments_AreRefused()
    {
        var args = JsonSerializer.SerializeToElement(new
        {
            habit_id = Guid.NewGuid(),
            skip_id = Guid.NewGuid(),
            items = new[] { new { habit_id = Guid.NewGuid(), skip_id = Guid.NewGuid() } }
        });

        var result = await new UndoSkipHabitTool(_pipeline.Mediator).ExecuteAsync(args, _pipeline.User.Id, default);

        result.Error.Should().Contain("never both");
    }

    [Fact]
    public void Validators_RefuseOneOverTheMaximumWhole()
    {
        var unlog = Enumerable.Range(0, 101).Select(_ => new BulkUnlogItem(Guid.NewGuid())).ToList();
        var undo = Enumerable.Range(0, 101).Select(_ => new BulkUndoSkipItem(Guid.NewGuid(), Guid.NewGuid())).ToList();

        new BulkUnlogHabitsCommandValidator().Validate(new BulkUnlogHabitsCommand(Guid.NewGuid(), unlog)).Errors
            .Should().ContainSingle().Which.ErrorCode.Should().Be(ValidationErrorCodes.BulkUnlogLimit);
        new BulkUndoSkipHabitsCommandValidator().Validate(new BulkUndoSkipHabitsCommand(Guid.NewGuid(), undo)).Errors
            .Should().ContainSingle().Which.ErrorCode.Should().Be(ValidationErrorCodes.BulkUndoSkipLimit);
    }

    [Fact]
    public async Task UnlogItems_RemoveEachCompletionAndNameTheItemWithNone()
    {
        _pipeline.UnitOfWork.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task<Result<BulkUnlogResult>>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task<Result<BulkUnlogResult>>>>()(call.Arg<CancellationToken>()));
        var today = new DateOnly(2026, 5, 1);
        var habits = Enumerable.Range(0, 3).Select(index =>
            Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, _pipeline.User.Id, $"Habit {index}", FrequencyUnit.Day, 1, today)).Value).ToList();
        habits[0].Log(today);
        habits[1].Log(today);
        _pipeline.Habits.AddRange(habits);
        var tool = new UnlogHabitTool(_pipeline.HabitRepository, _pipeline.UserDates, _pipeline.UnitOfWork,
            _pipeline.Services.GetRequiredService<IPayGateService>(), _pipeline.Streaks,
            _pipeline.Services.GetRequiredService<IGoalCompletionService>(), _pipeline.Mediator);
        var args = JsonSerializer.SerializeToElement(new { items = habits.Select(habit => new { habit_id = habit.Id }) });

        var result = await tool.ExecuteAsync(args, _pipeline.User.Id, default);

        result.Success.Should().BeTrue(result.Error);
        result.EntityName.Should().Contain("Unlogged 2 of 3");
        habits.Take(2).SelectMany(habit => habit.Logs).Should().OnlyContain(log => log.IsDeleted);
        var failed = JsonSerializer.SerializeToElement(result.Payload).GetProperty("failed").EnumerateArray().Should().ContainSingle().Subject;
        failed.GetProperty("habit_id").GetGuid().Should().Be(habits[2].Id);
        failed.GetProperty("error_code").GetString().Should().Be(DomainErrors.LogNotFoundForDate.Code);
    }

    [Fact]
    public void Result_NamesEachFailedItemWithItsCodeAndReason()
    {
        var failed = Guid.NewGuid();
        var result = BulkItemsToolResult.Build("Unlogged",
        [
            new BulkUnlogItemResult(0, BulkItemStatus.Success, Guid.NewGuid()),
            new BulkUnlogItemResult(1, BulkItemStatus.Failed, failed, "No completion on that date.", "LOG_NOT_FOUND_FOR_DATE")
        ]);

        result.Success.Should().BeTrue();
        result.EntityName.Should().Contain("Unlogged 1 of 2").And.Contain("Partial result.");
        var payload = JsonSerializer.SerializeToElement(result.Payload);
        payload.GetProperty("partial").GetBoolean().Should().BeTrue();
        var item = payload.GetProperty("failed").EnumerateArray().Should().ContainSingle().Subject;
        item.GetProperty("habit_id").GetGuid().Should().Be(failed);
        item.GetProperty("error_code").GetString().Should().Be("LOG_NOT_FOUND_FOR_DATE");
        item.GetProperty("error").GetString().Should().Be("No completion on that date.");
    }

    [Fact]
    public void Result_OfOnlySuccesses_HasNoFailedList()
    {
        var result = BulkItemsToolResult.Build("Unlogged", [new BulkUnlogItemResult(0, BulkItemStatus.Success, Guid.NewGuid())]);

        JsonSerializer.SerializeToElement(result.Payload).TryGetProperty("failed", out _).Should().BeFalse();
        result.EntityName.Should().Contain("Complete result.");
    }
}
