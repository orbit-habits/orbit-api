using System.Linq.Expressions;
using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Application.Habits.Commands;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.ValueObjects;

namespace Orbit.Application.Tests.Chat.Tools;

public sealed class BulkDuplicateChecklistLinksToolTests : IDisposable
{
    private readonly ChatToolPipeline _pipeline = new();
    private Guid UserId => _pipeline.User.Id;

    public BulkDuplicateChecklistLinksToolTests()
    {
        _pipeline.AppConfig.GetAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(1000);
        _pipeline.UnitOfWork.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task<Result<BulkDuplicateResult>>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task<Result<BulkDuplicateResult>>>>()(call.Arg<CancellationToken>()));
    }

    public void Dispose() => _pipeline.Dispose();

    private IAiTool Tool(string name) => name switch
    {
        "duplicate_habit" => new DuplicateHabitTool(_pipeline.Mediator, _pipeline.HabitRepository),
        "update_checklist" => new UpdateChecklistTool(_pipeline.Mediator, _pipeline.HabitRepository),
        _ => new LinkGoalsToHabitTool(_pipeline.Mediator, _pipeline.HabitRepository)
    };

    private List<Habit> AddHabits(int count)
    {
        var habits = Enumerable.Range(0, count).Select(index => HabitToolTestFactory.CreateHabit(UserId, $"Habit {index}")).ToList();
        _pipeline.Habits.AddRange(habits);
        return habits;
    }

    [Theory]
    [InlineData("duplicate_habit")]
    [InlineData("update_checklist")]
    [InlineData("link_goals_to_habit")]
    public void Schema_KeepsTheSingleArgumentsAndAddsItemsWithTheMaximum(string tool)
    {
        var schema = JsonSerializer.SerializeToElement(Tool(tool).GetParameterSchema());

        schema.GetProperty("properties").GetProperty("habit_id").GetProperty("type").GetString().Should().Be("string");
        schema.GetProperty("properties").GetProperty("items").GetProperty("maxItems").GetInt32().Should().Be(100);
        schema.GetProperty("required").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Duplicate_EightyHabitsAndOneUnknown_AreOneLoadForEachLevelOneSaveAndTheUnknownIsNamed()
    {
        var habits = AddHabits(80);
        var unknown = Guid.NewGuid();
        var args = JsonSerializer.SerializeToElement(new { items = habits.Select(habit => new { habit_id = habit.Id }).Append(new { habit_id = unknown }) });

        var result = await Tool("duplicate_habit").ExecuteAsync(args, UserId, CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);
        result.EntityName.Should().Contain("Duplicated 80 of 81");
        _pipeline.Habits.Should().HaveCount(160);
        await _pipeline.HabitRepository.Received(2).FindTrackedAsync(
            Arg.Any<Expression<Func<Habit, bool>>>(), Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(), Arg.Any<CancellationToken>());
        await _pipeline.UnitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
        JsonSerializer.SerializeToElement(result.Payload).GetProperty("failed").EnumerateArray()
            .Should().ContainSingle().Which.GetProperty("habit_id").GetGuid().Should().Be(unknown);
    }

    [Fact]
    public async Task Duplicate_AnEndedHabitFailsAloneWithItsOwnMessage()
    {
        var habit = AddHabits(1)[0];
        var ended = Habit.Create(new HabitCreateParams(Orbit.Domain.Enums.HabitSchedule.Recurring, UserId, "Antibiotic",
            Orbit.Domain.Enums.FrequencyUnit.Day, 1, new DateOnly(2020, 1, 1), EndDate: new DateOnly(2020, 1, 5))).Value;
        _pipeline.Habits.Add(ended);
        var args = JsonSerializer.SerializeToElement(new { items = new[] { new { habit_id = habit.Id }, new { habit_id = ended.Id } } });

        var result = await Tool("duplicate_habit").ExecuteAsync(args, UserId, CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);
        _pipeline.Habits.Count(item => item.Title == "Antibiotic").Should().Be(1);
        JsonSerializer.SerializeToElement(result.Payload).GetProperty("failed").EnumerateArray()
            .Should().ContainSingle().Which.GetProperty("error_code").GetString().Should().Be(ErrorCodes.HabitEnded);
    }

    [Fact]
    public async Task Checklist_EachHabitGetsItsOwnListAndAnOverLimitListFailsAlone()
    {
        _pipeline.UnitOfWork.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task<Result<BulkUpdateChecklistResult>>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task<Result<BulkUpdateChecklistResult>>>>()(call.Arg<CancellationToken>()));
        var habits = AddHabits(3);
        var tooMany = Enumerable.Range(0, AppConstants.MaxChecklistItems + 1).Select(index => new { text = $"Step {index}" });
        var args = JsonSerializer.SerializeToElement(new
        {
            items = new object[]
            {
                new { habit_id = habits[0].Id, checklist_items = new[] { new { text = "A", is_checked = true } } },
                new { habit_id = habits[1].Id, checklist_items = new[] { new { text = "B", is_checked = false }, new { text = "C", is_checked = false } } },
                new { habit_id = habits[2].Id, checklist_items = tooMany }
            }
        });

        var result = await Tool("update_checklist").ExecuteAsync(args, UserId, CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);
        result.EntityName.Should().Contain("Updated the checklist of 2 of 3");
        habits[0].ChecklistItems.Select(item => (item.Text, item.IsChecked)).Should().Equal(("A", true));
        habits[1].ChecklistItems.Select(item => item.Text).Should().Equal("B", "C");
        habits[2].ChecklistItems.Should().BeEmpty();
        JsonSerializer.SerializeToElement(result.Payload).GetProperty("failed").EnumerateArray().Should().ContainSingle()
            .Which.GetProperty("error_code").GetString().Should().Be(ValidationErrorCodes.ChecklistItemLimit);
        await _pipeline.UnitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Checklist_AnItemToAddKeepsEachStoredStepWithItsState()
    {
        var habits = AddHabits(2);
        habits[0].UpdateChecklist([new ChecklistItem("Stretch", true)]);
        var args = JsonSerializer.SerializeToElement(new { items = habits.Select(habit => new { habit_id = habit.Id, item_to_add = "Walk" }) });

        var result = await Tool("update_checklist").ExecuteAsync(args, UserId, CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);
        habits[0].ChecklistItems.Select(item => (item.Text, item.IsChecked)).Should().Equal(("Stretch", true), ("Walk", false));
        habits[1].ChecklistItems.Select(item => (item.Text, item.IsChecked)).Should().Equal(("Walk", false));
        await _pipeline.UnitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Checklist_ManyItemsToAddForOneHabit_AreAllKeptInOrder()
    {
        var habit = AddHabits(1)[0];
        habit.UpdateChecklist([new ChecklistItem("Stretch", true)]);
        var args = JsonSerializer.SerializeToElement(new { items = new[] { "Milk", "Eggs" }.Select(text => new { habit_id = habit.Id, item_to_add = text }) });

        var result = await Tool("update_checklist").ExecuteAsync(args, UserId, CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);
        habit.ChecklistItems.Select(item => (item.Text, item.IsChecked)).Should().Equal(("Stretch", true), ("Milk", false), ("Eggs", false));
        await _pipeline.UnitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Checklist_ALongerListThatDropsAStoredState_IsRefusedAndNamesTheHabit()
    {
        var habit = AddHabits(1)[0];
        habit.UpdateChecklist([new ChecklistItem("Stretch", true)]);
        var args = JsonSerializer.SerializeToElement(new
        {
            items = new[] { new { habit_id = habit.Id, checklist_items = new[] { new { text = "Stretch" }, new { text = "Walk" } } } }
        });

        var result = await Tool("update_checklist").ExecuteAsync(args, UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().StartWith("Habit 0: ").And.Contain("preserve every stored item");
        habit.ChecklistItems.Select(item => (item.Text, item.IsChecked)).Should().Equal(("Stretch", true));
        await _pipeline.UnitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EmptyLists_ClearTheChecklistAndUnlinkTheGoals()
    {
        var habits = AddHabits(2);
        var goal = Goal.Create(UserId, "Race ready", 1, "goal").Value;
        _pipeline.Goals.Add(goal);
        foreach (var habit in habits)
        {
            habit.UpdateChecklist([new ChecklistItem("Stretch", false)]);
            habit.AddGoal(goal);
        }

        var cleared = await Tool("update_checklist").ExecuteAsync(JsonSerializer.SerializeToElement(new
        { items = habits.Select(habit => new { habit_id = habit.Id, checklist_items = Array.Empty<object>() }) }), UserId, CancellationToken.None);
        var unlinked = await Tool("link_goals_to_habit").ExecuteAsync(JsonSerializer.SerializeToElement(new
        { items = habits.Select(habit => new { habit_id = habit.Id, goal_ids = Array.Empty<Guid>() }) }), UserId, CancellationToken.None);

        cleared.Success.Should().BeTrue(cleared.Error);
        unlinked.Success.Should().BeTrue(unlinked.Error);
        habits.Should().OnlyContain(habit => habit.ChecklistItems.Count == 0 && habit.Goals.Count == 0);
    }

    [Theory]
    [InlineData("update_checklist")]
    [InlineData("link_goals_to_habit")]
    [InlineData("duplicate_habit")]
    public async Task Check_WithOneUnknownHabitPassesAndWithOnlyUnknownHabitsFails(string tool)
    {
        var known = AddHabits(1)[0].Id;
        var check = (IArgumentCheckTool)Tool(tool);
        object Item(Guid id) => tool switch
        {
            "update_checklist" => new { habit_id = id, checklist_items = new[] { new { text = "A" } } },
            "link_goals_to_habit" => new { habit_id = id, goal_ids = Array.Empty<Guid>() },
            _ => new { habit_id = id }
        };

        var mixed = await check.CheckArgumentsAsync(JsonSerializer.SerializeToElement(new { items = new[] { Item(known), Item(Guid.NewGuid()) } }), UserId, default);
        var unknown = await check.CheckArgumentsAsync(JsonSerializer.SerializeToElement(new { items = new[] { Item(Guid.NewGuid()) } }), UserId, default);

        mixed.IsSuccess.Should().BeTrue(mixed.IsFailure ? mixed.Error : null);
        unknown.ErrorCode.Should().Be(ErrorCodes.HabitNotFound);
    }

    [Fact]
    public async Task Links_EachHabitGetsItsOwnGoalsAndAnUnknownGoalFailsAlone()
    {
        var habits = AddHabits(2);
        var goal = Goal.Create(UserId, "Race ready", 1, "goal").Value;
        _pipeline.Goals.Add(goal);
        var args = JsonSerializer.SerializeToElement(new
        {
            items = new[]
            {
                new { habit_id = habits[0].Id, goal_ids = new[] { goal.Id } },
                new { habit_id = habits[1].Id, goal_ids = new[] { Guid.NewGuid() } }
            }
        });

        var result = await Tool("link_goals_to_habit").ExecuteAsync(args, UserId, CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);
        result.EntityName.Should().Contain("Linked goals to 1 of 2");
        habits[0].Goals.Should().ContainSingle().Which.Id.Should().Be(goal.Id);
        habits[1].Goals.Should().BeEmpty();
        JsonSerializer.SerializeToElement(result.Payload).GetProperty("failed").EnumerateArray().Should().ContainSingle()
            .Which.GetProperty("habit_id").GetGuid().Should().Be(habits[1].Id);
    }

    [Theory]
    [InlineData("update_checklist")]
    [InlineData("link_goals_to_habit")]
    public async Task ARepeatedHabitId_IsRefusedWholeAndWritesNothing(string tool)
    {
        var habit = AddHabits(1)[0];
        var args = JsonSerializer.SerializeToElement(new
        {
            items = new object[]
            {
                new { habit_id = habit.Id, checklist_items = new[] { new { text = "A" } }, goal_ids = Array.Empty<Guid>() },
                new { habit_id = habit.Id, checklist_items = new[] { new { text = "B" } }, goal_ids = Array.Empty<Guid>() }
            }
        });

        var result = await Tool(tool).ExecuteAsync(args, UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Contain(habit.Id.ToString());
        await _pipeline.UnitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Validators_RefuseOneOverTheMaximumWhole()
    {
        var ids = Enumerable.Range(0, 101).Select(_ => Guid.NewGuid()).ToList();

        new Orbit.Application.Habits.Validators.BulkDuplicateHabitsCommandValidator().Validate(
            new BulkDuplicateHabitsCommand(UserId, [.. ids.Select(id => new BulkDuplicateItem(id))])).Errors
            .Should().ContainSingle().Which.ErrorCode.Should().Be(ValidationErrorCodes.BulkDuplicateLimit);
        new Orbit.Application.Habits.Validators.BulkUpdateChecklistCommandValidator().Validate(
            new BulkUpdateChecklistCommand(UserId, [.. ids.Select(id => new BulkChecklistItem(id, []))])).Errors
            .Should().ContainSingle().Which.ErrorCode.Should().Be(ValidationErrorCodes.BulkChecklistLimit);
        new Orbit.Application.Habits.Validators.BulkLinkGoalsToHabitsCommandValidator().Validate(
            new BulkLinkGoalsToHabitsCommand(UserId, [.. ids.Select(id => new BulkLinkGoalsItem(id, []))])).Errors
            .Should().ContainSingle().Which.ErrorCode.Should().Be(ValidationErrorCodes.BulkLinkGoalsLimit);
    }
}
