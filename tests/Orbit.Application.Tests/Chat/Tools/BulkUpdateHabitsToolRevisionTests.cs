using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;

namespace Orbit.Application.Tests.Chat.Tools;

public sealed class BulkUpdateHabitsToolRevisionTests
{
    [Fact]
    public async Task RevisedItems_ExecutesOnlySelectedHabitWithEditedValue()
    {
        using var pipeline = new ChatToolPipeline();
        var userId = pipeline.User.Id;
        var selected = HabitToolTestFactory.CreateHabit(userId, "Selected");
        var removed = HabitToolTestFactory.CreateHabit(userId, "Removed");
        pipeline.Habits.AddRange([selected, removed]);
        var (selectedId, removedId) = (selected.Id, removed.Id);
        var args = JsonDocument.Parse($$$"""
            {"filter":{"habit_ids":["{{{selectedId}}}","{{{removedId}}}"]},"updates":{"emoji":"OLD"},"revised_items":[{"habit_id":"{{{selectedId}}}","updates":{"emoji":"✅"}}]}
            """).RootElement.Clone();

        var result = await new BulkUpdateHabitsTool(pipeline.Mediator)
            .ExecuteAsync(args, userId, CancellationToken.None);

        result.Success.Should().BeTrue();
        selected.Emoji.Should().Be("✅");
        removed.Emoji.Should().BeNull();
    }

    [Fact]
    public async Task Items_GiveEightyHabitsTheirOwnTitlesWithOneSave()
    {
        using var pipeline = new ChatToolPipeline();
        var userId = pipeline.User.Id;
        var habits = Enumerable.Range(0, 80).Select(index => HabitToolTestFactory.CreateHabit(userId, $"Old {index}")).ToList();
        pipeline.Habits.AddRange(habits);
        var args = JsonSerializer.SerializeToElement(new
        {
            items = habits.Select((habit, index) => new { habit_id = habit.Id, updates = new { title = $"New {index}" } })
        });

        var result = await new BulkUpdateHabitsTool(pipeline.Mediator).ExecuteAsync(args, userId, CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);
        habits.Select(habit => habit.Title).Should().Equal(Enumerable.Range(0, 80).Select(index => $"New {index}"));
        await pipeline.UnitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Items_OverTheMaximumAreRefusedWholeWithoutAWrite()
    {
        using var pipeline = new ChatToolPipeline();
        var userId = pipeline.User.Id;
        var habits = Enumerable.Range(0, 101).Select(index => HabitToolTestFactory.CreateHabit(userId, $"Old {index}")).ToList();
        pipeline.Habits.AddRange(habits);
        var args = JsonSerializer.SerializeToElement(new
        {
            items = habits.Select(habit => new { habit_id = habit.Id, updates = new { title = "New" } })
        });

        var result = await new BulkUpdateHabitsTool(pipeline.Mediator).ExecuteAsync(args, userId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("100");
        habits.Should().OnlyContain(habit => habit.Title.StartsWith("Old"));
        await pipeline.UnitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Items_ReportTheUnknownHabitAndApplyTheRest()
    {
        using var pipeline = new ChatToolPipeline();
        var userId = pipeline.User.Id;
        var habit = HabitToolTestFactory.CreateHabit(userId, "Old");
        pipeline.Habits.Add(habit);
        var unknown = Guid.NewGuid();
        var args = JsonSerializer.SerializeToElement(new
        {
            items = new[]
            {
                new { habit_id = habit.Id, updates = new { title = "New" } },
                new { habit_id = unknown, updates = new { title = "Ghost" } }
            }
        });

        var result = await new BulkUpdateHabitsTool(pipeline.Mediator).ExecuteAsync(args, userId, CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);
        habit.Title.Should().Be("New");
        var payload = JsonSerializer.SerializeToElement(result.Payload);
        payload.GetProperty("partial").GetBoolean().Should().BeTrue();
        var failed = payload.GetProperty("failed_items").EnumerateArray().Should().ContainSingle().Subject;
        failed.GetProperty("habit_id").GetGuid().Should().Be(unknown);
        failed.GetProperty("status").GetString().Should().Be("not_found");
    }

    [Theory]
    [InlineData("bulk_update_habits")]
    [InlineData("bulk_reschedule_habits")]
    public void Schema_ShowsItemsWithAMaximumOfOneHundred(string name)
    {
        using var pipeline = new ChatToolPipeline();
        IAiTool tool = name == "bulk_update_habits"
            ? new BulkUpdateHabitsTool(pipeline.Mediator)
            : new BulkRescheduleHabitsTool(pipeline.Mediator);

        var items = JsonSerializer.SerializeToElement(tool.GetParameterSchema()).GetProperty("properties").GetProperty("items");

        items.GetProperty("maxItems").GetInt32().Should().Be(100);
        items.GetProperty("items").GetProperty("properties").TryGetProperty("habit_id", out _).Should().BeTrue();
    }
}
