using System.Text.Json;
using FluentAssertions;
using MediatR;
using NSubstitute;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Domain.Enums;
using Orbit.Application.Habits.Commands;
using Orbit.Domain.Common;

namespace Orbit.Application.Tests.Chat.Tools;

public class CreateSubHabitToolTests : IDisposable
{
    private readonly ChatToolPipeline _pipeline = new();
    private readonly CreateSubHabitTool _tool;
    private readonly Orbit.Domain.Entities.Habit _parent;

    private Guid UserId => _pipeline.User.Id;
    private Guid ParentId => _parent.Id;

    public CreateSubHabitToolTests()
    {
        _parent = Orbit.Domain.Entities.Habit.Create(new Orbit.Domain.Entities.HabitCreateParams(HabitSchedule.Recurring, UserId, "Routine", FrequencyUnit.Day, 1, new DateOnly(2026, 5, 1))).Value;
        _pipeline.Habits.Add(_parent);
        _tool = new CreateSubHabitTool(_pipeline.Mediator);
    }
    public void Dispose() => _pipeline.Dispose();
    private Orbit.Domain.Entities.Habit SingleChild() => _pipeline.Habits.Single(habit => habit.ParentHabitId == ParentId);

    [Theory]
    [InlineData("123")]
    [InlineData("[null]")]
    [InlineData("[\"invalid\"]")]
    public async Task InvalidTagIds_FailBeforeCommand(string ids)
    {
        var result = await Execute($$"""{"parent_habit_id":"{{ParentId}}","title":"Child","tag_ids":{{ids}}}""");
        result.Success.Should().BeFalse();
        result.Error.Should().Contain("tag_ids");
        await _pipeline.UnitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("[{\"minutes_before\":30,\"when\":\"same_day\",\"time\":\"08:00\"}]")]
    [InlineData("[{\"when\":\"same_day\",\"time\":\"25:00\"}]")]
    public async Task InvalidRelativeReminders_FailBeforeCommand(string reminders)
    {
        var result = await Execute($$"""{"parent_habit_id":"{{ParentId}}","title":"Child","relative_reminders":{{reminders}}}""");
        result.Success.Should().BeFalse();
        result.Error.Should().Contain("relative_reminders");
        await _pipeline.UnitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("end_date", "\"2026-12-31\"")]
    [InlineData("checklist_items", "[{\"text\":\"Shoes\",\"is_checked\":true}]")]
    [InlineData("tag_ids", "[\"11111111-1111-1111-1111-111111111111\"]")]
    public async Task ChildFields_AreForwardedToCommand(string field, string value)
    {
        if (field == "tag_ids") { var tag = Orbit.Domain.Entities.Tag.Create(UserId, "Health", "#7c3aed").Value; _pipeline.Tags.Add(tag); value = $"[\"{tag.Id}\"]"; }
        var result = await Execute($$"""{"parent_habit_id":"{{ParentId}}","title":"Book","frequency_unit":"Day","{{field}}":{{value}}}""");
        result.Success.Should().BeTrue();
        var child = SingleChild();
        switch (field)
        {
            case "end_date": child.EndDate.Should().Be(new DateOnly(2026, 12, 31)); break;
            case "checklist_items": child.ChecklistItems.Should().ContainSingle(); break;
            case "tag_ids": child.Tags.Should().ContainSingle(); break;
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("OneTime")]
    public async Task ExplicitOneTimeFrequency_CreatesOneTimeChild(string? frequency)
    {
        JsonSerializer.SerializeToElement(_tool.GetParameterSchema()).GetProperty("properties")
            .GetProperty("frequency_unit").GetProperty("enum").EnumerateArray().Select(value => value.GetString())
            .Should().Contain("OneTime");
        var result = await Execute(JsonSerializer.Serialize(new { parent_habit_id = ParentId, title = "Book", frequency_unit = frequency }));
        result.Success.Should().BeTrue();
        SingleChild().Schedule.Should().Be(HabitSchedule.OneTime);
    }

    [Theory]
    [MemberData(nameof(OptionalParameterCases.Fields), typeof(CreateSubHabitTool), "", MemberType = typeof(OptionalParameterCases))]
    public async Task ModelOptionalNull_DispatchesLikeAbsent(string field)
    {
        var body = new Dictionary<string, object?> { ["parent_habit_id"] = ParentId, ["title"] = "Book" };
        var absent = OptionalToolArguments.OmitOptionalNulls(JsonSerializer.SerializeToElement(body), _tool.GetParameterSchema());
        (await _tool.ExecuteAsync(absent, UserId, default)).Success.Should().BeTrue();
        body[field] = null;
        var withNull = OptionalToolArguments.OmitOptionalNulls(JsonSerializer.SerializeToElement(body), _tool.GetParameterSchema());
        (await _tool.ExecuteAsync(withNull, UserId, default)).Success.Should().BeTrue();
        var children = _pipeline.Habits.Where(h => h.ParentHabitId == ParentId).ToList();
        children.Should().HaveCount(2);
        children[1].Should().BeEquivalentTo(children[0], opts => opts.ComparingByMembers<Orbit.Domain.Entities.Habit>().Excluding(h => h.Id).Excluding(h => h.Position).Excluding(h => h.CreatedAtUtc).Excluding(h => h.UpdatedAtUtc));
        children[1].FrequencyUnit.Should().Be(FrequencyUnit.Day);
    }

    [Fact]
    public async Task RelativeReminders_AreForwardedToCommand()
    {
        var result = await Execute($$"""{"parent_habit_id":"{{ParentId}}","title":"Book","due_time":"09:00","relative_reminders":[{"minutes_before":30}]}""");
        result.Success.Should().BeTrue();
        SingleChild().RelativeReminders.Should().ContainSingle(r => r.MinutesBefore == 30);
    }

    [Fact]
    public async Task SuccessfulCreation_ReturnsSuccessWithId()
    {
        var result = await Execute($$$"""{"parent_habit_id": "{{{ParentId}}}", "title": "Floss"}""");

        result.Success.Should().BeTrue();
        result.EntityId.Should().Be(SingleChild().Id.ToString());
        result.EntityName.Should().Be("Floss");
    }

    [Fact]
    public async Task ParentNotFound_ReturnsError()
    {
        _pipeline.Habits.Clear();

        var result = await Execute($$$"""{"parent_habit_id": "{{{ParentId}}}", "title": "Floss"}""");

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be(Orbit.Application.Common.ErrorMessages.ParentHabitNotFound.Code);
    }

    [Fact]
    public async Task MissingParentId_ReturnsError()
    {
        var result = await Execute("""{"title": "Floss"}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("parent_habit_id is required");
    }

    [Fact]
    public async Task MissingTitle_ReturnsError()
    {
        var result = await Execute($$$"""{"parent_habit_id": "{{{ParentId}}}"}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("title is required");
    }

    [Fact]
    public async Task WithSchedule_SendsCommandWithSchedule()
    {
        var result = await Execute($$$"""
        {
            "parent_habit_id": "{{{ParentId}}}",
            "title": "Floss",
            "frequency_unit": "Day",
            "frequency_quantity": 1,
            "due_time": "21:00"
        }
        """);

        result.Success.Should().BeTrue();
        SingleChild().Should().Match<Orbit.Domain.Entities.Habit>(cmd => cmd.Title == "Floss" && cmd.FrequencyUnit == FrequencyUnit.Day && cmd.FrequencyQuantity == 1);
    }

    [Fact]
    public async Task WithIntervalOverride_SendsExplicitInterval()
    {
        var result = await Execute($$$"""
        {
            "parent_habit_id": "{{{ParentId}}}",
            "title": "Weekly Child",
            "frequency_unit": "Week",
            "frequency_quantity": 1,
            "interval_weeks": 1
        }
        """);

        result.Success.Should().BeTrue();
        SingleChild().Should().Match<Orbit.Domain.Entities.Habit>(cmd => cmd.FrequencyUnit == FrequencyUnit.Week && cmd.FrequencyQuantity == 1 && cmd.IntervalWeeks == 1);
    }

    [Fact]
    public async Task WithEmoji_SendsCommandWithEmoji()
    {
        var result = await Execute($$$"""{"parent_habit_id": "{{{ParentId}}}", "title": "Floss", "emoji": "🦷"}""");

        result.Success.Should().BeTrue();
        SingleChild().Should().Match<Orbit.Domain.Entities.Habit>(cmd => cmd.Title == "Floss" && cmd.Emoji == "🦷");
    }

    [Fact]
    public async Task WithBooleanFlags_ParsesCorrectly()
    {
        var result = await Execute($$$"""
        {
            "parent_habit_id": "{{{ParentId}}}",
            "title": "Smoke less",
            "is_bad_habit": true,
            "reminder_enabled": true
        }
        """);

        result.Success.Should().BeTrue();
        SingleChild().IsBadHabit.Should().BeTrue();
    }

    [Fact]
    public async Task InvalidParentGuid_ReturnsError()
    {
        var result = await Execute("""{"parent_habit_id": "not-a-guid", "title": "Sub"}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("parent_habit_id is required");
    }

    [Fact]
    public async Task DueTimedSubHabit_WithScheduledReminders_PassesClockTimeToDomain()
    {
        var result = await Execute($$$"""
        {
            "parent_habit_id": "{{{ParentId}}}",
            "title": "Warm up",
            "due_time": "08:00",
            "reminder_enabled": true,
            "scheduled_reminders": [
                {"when": "same_day", "time": "07:30"}
            ]
        }
        """);

        result.Success.Should().BeTrue();
        SingleChild().RelativeReminders.Should().ContainSingle(r => r.When == ScheduledReminderWhen.SameDay && r.Time == new TimeOnly(7, 30));
    }

    [Fact]
    public async Task DueTimedSubHabit_WithDayBeforeScheduledReminder_PassesClockTimeToDomain()
    {
        var result = await Execute($$$"""
        {
            "parent_habit_id": "{{{ParentId}}}",
            "title": "Warm up",
            "due_time": "08:00",
            "reminder_enabled": true,
            "scheduled_reminders": [{"when": "day_before", "time": "20:00"}]
        }
        """);

        result.Success.Should().BeTrue();
        SingleChild().RelativeReminders.Should().ContainSingle(r => r.When == ScheduledReminderWhen.DayBefore && r.Time == new TimeOnly(20, 0));
    }

    [Fact]
    public async Task NoDueTimeSubHabit_KeepsScheduledReminderStore()
    {
        var result = await Execute($$$"""
        {
            "parent_habit_id": "{{{ParentId}}}",
            "title": "Appointment",
            "reminder_enabled": true,
            "scheduled_reminders": [
                {"when": "same_day", "time": "09:00"},
                {"when": "day_before", "time": "18:00"}
            ]
        }
        """);

        result.Success.Should().BeTrue();
        SingleChild().ScheduledReminders.Should().HaveCount(2);
    }

    private async Task<ToolResult> Execute(string json)
    {
        var args = JsonDocument.Parse(json).RootElement;
        return await _tool.ExecuteAsync(args, UserId, CancellationToken.None);
    }
}
