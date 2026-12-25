using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Validators;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Services;

namespace Orbit.Infrastructure.Tests.Services;

/// <summary>A call that holds one entry for each record shows one line for each entry, and a removed line leaves the others whole.</summary>
public partial class AgentChatWriteHoldTests
{
    private static readonly DateOnly EntryDay = new(2026, 4, 3);

    [Fact]
    public async Task BulkUpdate_ShowsTheOldAndNewLinksOfAnItemThatChangesOnlyLinks()
    {
        var world = await SeedLinksAsync();
        var preview = await PreviewEntriesAsync("bulk_update_habits", Entries(
            new { habit_id = world.Run.Id, updates = new { }, tag_ids = new[] { world.NewTag.Id }, goal_ids = Array.Empty<Guid>(), parent_habit_id = world.Evening.Id },
            new { habit_id = world.Read.Id, updates = new { }, clear_parent = true }));

        preview!.Items.Should().HaveCount(2);
        var run = preview.Items!.Single(item => item.EntityId == world.Run.Id).Fields;
        run.Single(field => field.Field == "tag_ids").Should().Match<PendingOperationChange>(field => field.OldValue == "Old tag" && field.NewValue == "New tag");
        run.Single(field => field.Field == "goal_ids").Should().Match<PendingOperationChange>(field => field.OldValue == "Old goal" && field.NewValue == "");
        run.Single(field => field.Field == "parent_habit_id").Should().Match<PendingOperationChange>(field => field.OldValue == "Morning" && field.NewValue == "Evening");
        run.Should().OnlyContain(field => !field.IsEditable);
        preview.Items!.Single(item => item.EntityId == world.Read.Id).Fields.Single(field => field.Field == "clear_parent").OldValue.Should().Be("Morning");
        preview.Changes.Should().HaveCount(4);
    }

    [Fact]
    public async Task OneUpdate_ShowsFromWhereTheItemMoves()
    {
        var world = await SeedLinksAsync();

        var outside = await PreviewEntriesAsync("update_habit", JsonSerializer.SerializeToElement(new { habit_id = world.Read.Id, clear_parent = true, due_time = "12:00" }));
        var over = await PreviewEntriesAsync("update_habit", JsonSerializer.SerializeToElement(new { habit_id = world.Run.Id, parent_habit_id = world.Evening.Id }));

        outside!.Items!.Single().Fields.Single(field => field.Field == "clear_parent").OldValue.Should().Be("Morning");
        over!.Items!.Single().Fields.Single(field => field.Field == "parent_habit_id").Should().Match<PendingOperationChange>(field => field.OldValue == "Morning" && field.NewValue == "Evening");
    }

    [Theory]
    [InlineData("tag")]
    [InlineData("goal")]
    [InlineData("parent")]
    public async Task BulkUpdate_AChangedLinkTargetMakesThePreviewStale(string target)
    {
        var world = await SeedLinksAsync();
        var arguments = Entries(new { habit_id = world.Run.Id, updates = new { }, tag_ids = new[] { world.NewTag.Id }, goal_ids = new[] { world.NewGoal.Id }, parent_habit_id = world.Evening.Id });
        var before = await PreviewEntriesAsync("bulk_update_habits", arguments);
        if (target == "tag") world.NewTag.Update("Other tag", "#654321");
        if (target == "goal") world.NewGoal.Update("Other goal", null, 30, "runs", null);
        if (target == "parent") world.Evening.SetParentHabitId(world.Read.Id);
        object changed = target switch { "tag" => world.NewTag, "goal" => world.NewGoal, _ => world.Evening };
        _dbContext.Entry(changed).State = EntityState.Modified;
        await _dbContext.SaveChangesAsync();

        var after = await PreviewEntriesAsync("bulk_update_habits", arguments);

        after!.PreviewFingerprint.Should().NotBe(before!.PreviewFingerprint);
    }

    [Fact]
    public async Task BulkUpdate_ALinkToAnotherAccountHasNoPreview()
    {
        var world = await SeedLinksAsync();

        (await PreviewEntriesAsync("bulk_update_habits", Entries(
            new { habit_id = world.Run.Id, updates = new { }, goal_ids = new[] { Guid.NewGuid() } }))).Should().BeNull();
    }

    [Fact]
    public async Task BulkUpdate_RemovingOneLineKeepsTheLinksOfTheOthers()
    {
        var world = await SeedLinksAsync();
        var arguments = Entries(
            new { habit_id = world.Run.Id, updates = new { }, goal_ids = new[] { world.NewGoal.Id } },
            new { habit_id = world.Read.Id, updates = new { title = "Read more" } });

        var items = (await ReviseEntriesAsync("bulk_update_habits", arguments, preview => [preview.Items!.Single(item => item.EntityId == world.Run.Id).ItemId]))
            .GetProperty("items");

        items.GetArrayLength().Should().Be(1);
        items[0].GetProperty("habit_id").GetGuid().Should().Be(world.Run.Id);
        items[0].GetProperty("goal_ids")[0].GetGuid().Should().Be(world.NewGoal.Id);
    }

    [Theory]
    [InlineData("unlog_habit", "date", "2026-04-02", null, "2026-04-02")]
    [InlineData("undo_skip_habit", "date", "2026-04-02", null, "2026-04-02")]
    [InlineData("update_checklist", "item_to_add", "Shoes", null, "Shoes")]
    [InlineData("move_habit", "new_parent_id", "$evening", "Morning", "Evening")]
    [InlineData("move_habit_parent", "parent_id", "$evening", "Morning", "Evening")]
    [InlineData("link_goals_to_habit", "goal_ids", "$goals", "Old goal", "New goal")]
    public async Task ListCall_ShowsOneLineForEachHabitAndKeepsTheSelectedOnes(
        string operation, string field, string value, string? oldValue, string newValue)
    {
        var world = await SeedLinksAsync();
        object argument = value switch
        {
            "$evening" => world.Evening.Id,
            "$goals" => new[] { world.NewGoal.Id },
            _ => value
        };
        var arguments = Entries([.. new[] { world.Run, world.Read }.Select(habit =>
            (object)new Dictionary<string, object> { ["habit_id"] = habit.Id, [field] = argument })]);

        var preview = await PreviewEntriesAsync(operation, arguments);

        preview!.Items!.Select(item => item.EntityName).Should().Equal("Run", "Read");
        preview.ChangeTargetCount.Should().Be(2);
        preview.Items![0].Fields.Should().ContainSingle(change => change.Field == field)
            .Which.Should().Match<PendingOperationChange>(change => change.OldValue == oldValue && change.NewValue == newValue && !change.IsEditable);
        preview.Items.SelectMany(item => item.Fields).Should().NotContain(change => change.Field == "habit_id");
        (await ReviseEntriesAsync(operation, arguments, held => [held.Items![1].ItemId]))
            .GetProperty("items").EnumerateArray().Single().GetProperty("habit_id").GetGuid().Should().Be(world.Read.Id);
    }

    [Fact]
    public async Task ListCall_AnUnknownHabitHasNoLineAndTheOthersStay()
    {
        var world = await SeedLinksAsync();
        var arguments = Entries(new { habit_id = Guid.NewGuid(), date = "2026-04-02" }, new { habit_id = world.Read.Id, date = "2026-04-02" });

        var preview = await PreviewEntriesAsync("unlog_habit", arguments);

        preview!.Items!.Single().Should().Match<PendingOperationItem>(item => item.EntityName == "Read");
        (await ReviseEntriesAsync("unlog_habit", arguments, held => [held.Items!.Single().ItemId]))
            .GetProperty("items").EnumerateArray().Single().GetProperty("habit_id").GetGuid().Should().Be(world.Read.Id);
        (await PreviewEntriesAsync("unlog_habit", Entries(new { habit_id = Guid.NewGuid() }))).Should().BeNull();
    }

    [Fact]
    public async Task ListCall_TwoDatesOfOneHabitAreTwoLines()
    {
        var world = await SeedLinksAsync();
        var arguments = Entries(new { habit_id = world.Run.Id, date = "2026-04-01" }, new { habit_id = world.Run.Id, date = "2026-04-02" });

        var kept = await ReviseEntriesAsync("unlog_habit", arguments, held => [held.Items![1].ItemId]);

        kept.GetProperty("items").EnumerateArray().Single().GetProperty("date").GetString().Should().Be("2026-04-02");
    }

    [Fact]
    public async Task ListCall_NewTagsAndTemplatesShowTheirOwnNames()
    {
        var tags = await PreviewEntriesAsync("create_tag", Entries(new { name = "Home", color = "#112233" }, new { name = "Work", color = "#445566" }));
        var templates = await PreviewEntriesAsync("create_checklist_template",
            JsonSerializer.SerializeToElement(new { templates = new[] { new { name = "Trip", items = new[] { "Bag" } }, new { name = "Gym", items = new[] { "Towel" } } } }));

        tags!.Items!.Select(item => item.EntityName).Should().Equal("Home", "Work");
        templates!.Items!.Select(item => item.EntityName).Should().Equal("Trip", "Gym");
    }

    [Theory]
    [InlineData("restore_habits", "habit_ids")]
    [InlineData("restore_tags", "tag_ids")]
    public async Task Restore_ShowsTheNameOfEachDeletedRecordAndKeepsTheSelectedOnes(string operation, string field)
    {
        var world = await SeedLinksAsync();
        world.Run.SoftDelete();
        world.Read.SoftDelete();
        world.OldTag.SoftDelete();
        world.NewTag.SoftDelete();
        await _dbContext.SaveChangesAsync();
        Guid[] ids = operation == "restore_tags" ? [world.OldTag.Id, world.NewTag.Id] : [world.Run.Id, world.Read.Id];
        var arguments = JsonSerializer.SerializeToElement(new Dictionary<string, object> { [field] = ids });

        var preview = await PreviewEntriesAsync(operation, arguments);

        preview!.Items!.Select(item => item.EntityName).Should().Equal(operation == "restore_tags" ? ["New tag", "Old tag"] : ["Read", "Run"]);
        (await ReviseEntriesAsync(operation, arguments, held => [held.Items![0].ItemId]))
            .GetProperty(field).EnumerateArray().Single().GetGuid().Should().Be(ids[1]);
        (await PreviewEntriesAsync(operation, JsonSerializer.SerializeToElement(
            new Dictionary<string, object> { [field] = new[] { Guid.NewGuid() } }))).Should().BeNull();
    }

    private static JsonElement Entries(params object[] items) => JsonSerializer.SerializeToElement(new { items });

    private static AiToolRegistry EntryTools(string operation) => new([new StubTool(operation)]);

    private PendingOperationChangePreviewer EntryPreviewer(string operation)
    {
        var dates = Substitute.For<IUserDateService>();
        dates.GetUserTodayAsync(_userId, Arg.Any<CancellationToken>()).Returns(EntryDay);
        return new(new GenericRepository<Habit>(_dbContext), new GenericRepository<Goal>(_dbContext), new GenericRepository<Tag>(_dbContext),
            dates, EntryTools(operation), templateRepository: new GenericRepository<ChecklistTemplate>(_dbContext));
    }

    private async Task<PendingOperationChangePreview?> PreviewEntriesAsync(string operation, JsonElement arguments)
    {
        _dbContext.ChangeTracker.Clear();
        return (await EntryPreviewer(operation).PreviewAsync(_userId, operation, arguments)).Value;
    }

    private async Task<JsonElement> ReviseEntriesAsync(string operation, JsonElement arguments,
        Func<PendingAgentOperation, IEnumerable<string>> keep)
    {
        var tools = EntryTools(operation);
        var previewer = EntryPreviewer(operation);
        var held = await CreateExecutor(tools, previewer).ExecuteAsync(new AgentExecuteOperationRequest(_userId, operation,
            arguments, AgentExecutionSurface.Chat, AgentAuthMethod.Jwt, IncludeChangePreview: true));
        var pending = held.PendingOperation!;
        var revisions = new PendingOperationRevisionService(_pendingOperationStore, previewer,
            new RevisePendingOperationRequestValidator(), tools);

        var result = await revisions.ReviseAsync(_userId, pending.Id, new RevisePendingOperationRequest(pending.PreviewFingerprint!,
            [.. keep(pending).Select(id => new RevisedPendingOperationItem(id))]), default);

        result.IsSuccess.Should().BeTrue(result.Error);
        result.Preview!.Items.Should().ContainSingle();
        var execution = _pendingOperationStore.GetExecution(_userId, pending.Id)!;
        (await revisions.IsCurrentAsync(_userId, execution, default)).Should().BeTrue();
        return execution.Arguments;
    }

    private async Task<LinkWorld> SeedLinksAsync()
    {
        Habit NewHabit(string title, Guid? parent = null) => Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, _userId, title,
            FrequencyUnit.Day, 1, EntryDay, ParentHabitId: parent)).Value;
        var morning = NewHabit("Morning");
        var world = new LinkWorld(NewHabit("Evening"), NewHabit("Run", morning.Id), NewHabit("Read", morning.Id),
            Tag.Create(_userId, "Old tag", "#123456").Value, Tag.Create(_userId, "New tag", "#123456").Value,
            Goal.Create(_userId, "New goal", 20, "runs").Value);
        var oldGoal = Goal.Create(_userId, "Old goal", 10, "runs").Value;
        world.Run.AddTag(world.OldTag);
        world.Run.AddGoal(oldGoal);
        _dbContext.Habits.AddRange(morning, world.Evening, world.Run, world.Read);
        _dbContext.Tags.AddRange(world.OldTag, world.NewTag);
        _dbContext.Goals.AddRange(oldGoal, world.NewGoal);
        await _dbContext.SaveChangesAsync();
        return world;
    }

    private sealed record LinkWorld(Habit Evening, Habit Run, Habit Read, Tag OldTag, Tag NewTag, Goal NewGoal);
}
