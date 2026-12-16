using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Application.Habits.Commands;
using Orbit.Application.Habits.Validators;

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
            new UnlogHabitTool(null!, null!, null!, null!, null!, null!).GetParameterSchema(),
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
}
