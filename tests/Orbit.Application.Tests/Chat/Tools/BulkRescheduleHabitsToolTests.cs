using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Domain.Entities;

namespace Orbit.Application.Tests.Chat.Tools;

public sealed class BulkRescheduleHabitsToolTests
{
    [Fact]
    public async Task IndividualDates_AreExposedToTheModelAndUseExistingCommands()
    {
        using var pipeline = new ChatToolPipeline();
        var user = pipeline.User.Id;
        var keepHabit = HabitToolTestFactory.CreateHabit(user, "Keep");
        var moveHabit = HabitToolTestFactory.CreateHabit(user, "Move");
        pipeline.Habits.AddRange([keepHabit, moveHabit]);
        var (keep, move) = (keepHabit.Id, moveHabit.Id);
        var args = JsonSerializer.SerializeToElement(new
        {
            revised_items = new[]
            {
                new { habit_id = keep, updates = new { due_date = "2026-04-03" } },
                new { habit_id = move, updates = new { due_date = "2026-04-04" } }
            }
        });
        var tool = new BulkRescheduleHabitsTool(pipeline.Mediator);

        ChatToolArgumentCheck.HasValidShape(tool, args).Should().BeTrue();
        var result = await tool.ExecuteAsync(args, user, default);

        result.Success.Should().BeTrue(result.Error);
        keepHabit.NextDueDate.Should().Be(new DateOnly(2026, 4, 3));
        moveHabit.NextDueDate.Should().Be(new DateOnly(2026, 4, 4));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("[{\"habit_id\":\"invalid\",\"updates\":{\"due_date\":\"2026-04-04\"}}]")]
    [InlineData("[{\"habit_id\":\"11111111-1111-1111-1111-111111111111\",\"updates\":{\"due_date\":\"invalid\"}}]")]
    [InlineData("[{\"habit_id\":\"11111111-1111-1111-1111-111111111111\",\"updates\":{}}]")]
    public async Task InvalidPlan_IsRejectedBeforeAnyWrite(string items)
    {
        using var pipeline = new ChatToolPipeline();
        var args = JsonDocument.Parse("{\"revised_items\":" + items + "}").RootElement;

        var result = await new BulkRescheduleHabitsTool(pipeline.Mediator).CheckArgumentsAsync(args, pipeline.User.Id, default);

        result.IsFailure.Should().BeTrue();
        await pipeline.UnitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }
}
