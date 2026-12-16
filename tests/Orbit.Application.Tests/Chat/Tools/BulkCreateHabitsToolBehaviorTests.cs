using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;

namespace Orbit.Application.Tests.Chat.Tools;

public sealed class BulkCreateHabitsToolBehaviorTests : IDisposable
{
    private readonly ChatToolPipeline _pipeline = new();
    private readonly BulkCreateHabitsTool _tool;

    public BulkCreateHabitsToolBehaviorTests() => _tool = new BulkCreateHabitsTool(_pipeline.Mediator);

    public void Dispose() => _pipeline.Dispose();

    [Fact]
    public async Task HabitIdThatIsNotAGuid_AsksForAChoiceAndWritesNothing()
    {
        var result = await Execute("""{"habits":[{"title":"Gym","habit_id":"not-a-guid"}]}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Be("habit_choice_required");
        _pipeline.Habits.Should().BeEmpty();
    }

    [Fact]
    public async Task PlacementWithoutAParent_IsInvalidInTheRunAndInTheCheck()
    {
        const string json = """{"habits":[{"title":"Gym","frequency_unit":"Day","placement":"sub_habit"}]}""";

        var result = await Execute(json);
        var check = await _tool.CheckArgumentsAsync(JsonDocument.Parse(json).RootElement, _pipeline.User.Id, default);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("invalid_placement");
        check.IsFailure.Should().BeTrue();
        _pipeline.Habits.Should().BeEmpty();
    }

    [Fact]
    public async Task StartDateThatDiffersFromTheDueDateOfAOneTimeTask_IsRefusedByName()
    {
        const string json = """{"habits":[{"title":"Exam","frequency_unit":"OneTime","start_date":"2026-05-01","due_date":"2026-05-02"}]}""";

        var result = await Execute(json);
        var check = await _tool.CheckArgumentsAsync(JsonDocument.Parse(json).RootElement, _pipeline.User.Id, default);

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be(ValidationErrorCodes.StartDateDueDateConflict);
        check.ErrorCode.Should().Be(ValidationErrorCodes.StartDateDueDateConflict);
        _pipeline.Habits.Should().BeEmpty();
    }

    [Fact]
    public async Task StartDateOfAOneTimeTask_BecomesItsDueDate()
    {
        var result = await Execute("""{"habits":[{"title":"Exam","frequency_unit":"OneTime","start_date":"2026-05-01"}]}""");

        result.Success.Should().BeTrue(result.Error);
        var habit = _pipeline.Habits.Single();
        habit.NextDueDate.Should().Be(new DateOnly(2026, 5, 1));
    }

    [Fact]
    public async Task NestedPlacements_ChecklistItemJoinsTheNewParentAndNewParentStandsAlone()
    {
        var result = await Execute("""
            {"habits":[{"title":"Routine","frequency_unit":"Day","sub_habits":[
              {"title":"Step one","placement":"checklist_item"},
              {"title":"Separate","frequency_unit":"Day","placement":"new_parent"},
              {"title":"Real child"}]}]}
            """);

        result.Success.Should().BeTrue(result.Error);
        var routine = _pipeline.Habits.Single(habit => habit.Title == "Routine");
        routine.ChecklistItems.Should().ContainSingle(item => item.Text == "Step one");
        _pipeline.Habits.Single(habit => habit.Title == "Separate").ParentHabitId.Should().BeNull();
        _pipeline.Habits.Single(habit => habit.Title == "Real child").ParentHabitId.Should().Be(routine.Id);
        _pipeline.Habits.Should().HaveCount(3);
    }

    private async Task<ToolResult> Execute(string json) =>
        await _tool.ExecuteAsync(JsonDocument.Parse(json).RootElement, _pipeline.User.Id, CancellationToken.None);
}
