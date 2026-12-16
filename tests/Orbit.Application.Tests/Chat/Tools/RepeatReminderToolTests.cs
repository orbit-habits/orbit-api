using System.Text.Json;
using FluentAssertions;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Domain.Enums;

namespace Orbit.Application.Tests.Chat.Tools;

public sealed class RepeatReminderToolTests
{
    [Fact]
    public void UpdateArguments_AcceptRepeatAndClearItExplicitly()
    {
        var parsed = BulkHabitToolArguments.ParseUpdateFields(JsonSerializer.SerializeToElement(new
        {
            repeat_reminder = new { interval_minutes = 480, active_start = "22:00", active_end = "06:00" }
        }));
        parsed.Error.Should().BeNull();
        parsed.Changes!.RepeatReminder!.IntervalMinutes.Should().Be(480);
        parsed.Changes.RepeatReminder.ActiveEnd.Should().Be(new TimeOnly(6, 0));
        parsed.Changes.ReminderEnabled.Should().BeTrue();
        var clear = BulkHabitToolArguments.ParseUpdateFields(JsonSerializer.SerializeToElement(new { clear_fields = new[] { "repeat_reminder" } }));
        clear.Error.Should().BeNull();
        clear.Changes!.HasRepeatReminder.Should().BeTrue();
        clear.Changes.RepeatReminder.Should().BeNull();
    }

    [Fact]
    public async Task CreateHabit_ForwardsRepeatFromModelArgumentsToTheAppCommand()
    {
        using var pipeline = new ChatToolPipeline();
        var tool = new CreateHabitTool(pipeline.UserDates, pipeline.Mediator);
        var args = JsonSerializer.SerializeToElement(new
        {
            title = "Drink water",
            frequency_unit = "Day",
            frequency_quantity = 1,
            repeat_reminder = new { interval_minutes = 30 }
        });
        (await tool.ExecuteAsync(args, pipeline.User.Id, default)).Success.Should().BeTrue();
        var created = pipeline.Habits.Should().ContainSingle().Subject;
        created.ReminderEnabled.Should().BeTrue();
        created.RepeatReminder.Should().NotBeNull();
        created.RepeatReminder!.IntervalMinutes.Should().Be(30);
    }

    [Fact]
    public async Task GeneralRepeat_DoesNotAskForAnUnneededHabitFrequency()
    {
        using var pipeline = new ChatToolPipeline();
        var tool = new CreateHabitTool(pipeline.UserDates, pipeline.Mediator);
        var args = JsonSerializer.SerializeToElement(new
        {
            title = "Water habit",
            is_general = true,
            repeat_reminder = new { interval_minutes = 30 }
        });
        tool.NeedsClarification(args).Should().BeFalse();
        (await tool.ExecuteAsync(args, pipeline.User.Id, default)).Success.Should().BeTrue();
        var created = pipeline.Habits.Should().ContainSingle().Subject;
        created.Schedule.Should().Be(HabitSchedule.General);
        created.RepeatReminder.Should().NotBeNull();
        created.RepeatReminder!.IntervalMinutes.Should().Be(30);
    }

    [Fact]
    public async Task BulkCreate_ForwardsTheRepeatSettingsForEveryHabit()
    {
        using var pipeline = new ChatToolPipeline();
        var args = JsonSerializer.SerializeToElement(new
        {
            habits = new[]
            {
                new { title = "Drink water", is_general = true, repeat_reminder = new { interval_minutes = 30 } },
                new { title = "Take medicine", is_general = true, repeat_reminder = new { interval_minutes = 480 } }
            }
        });
        (await new BulkCreateHabitsTool(pipeline.Mediator).ExecuteAsync(args, pipeline.User.Id, default)).Success.Should().BeTrue();
        pipeline.Habits.Select(h => (h.ReminderEnabled, h.RepeatReminder?.IntervalMinutes))
            .Should().Equal((true, 30), (true, 480));
    }

    [Theory]
    [InlineData(14)]
    [InlineData(90)]
    [InlineData(1440)]
    public void UnsupportedIntervals_AreRejectedBeforeExecution(int minutes)
    {
        var parsed = BulkHabitToolArguments.ParseUpdateFields(JsonSerializer.SerializeToElement(new
        {
            repeat_reminder = new { interval_minutes = minutes }
        }));
        parsed.Error.Should().NotBeNull();
    }
}
