using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Tests.Chat;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>A person with groups of several levels asks Orbit to put loose tasks in order.</summary>
public sealed partial class ChatWriteHoldHandlerTests
{
    private const string OrganizeRequest = "Organize my tasks of today in the fewest items possible.";

    [Fact]
    public async Task Groups_AGroupThatExistsShowsEveryLevelThatItWillHave()
    {
        var home = LooseTask("New home", "🏠");
        var kitchen = LooseTask("Kitchen", parent: home);
        var fridge = LooseTask("Buy the fridge", parent: kitchen);
        var keys = LooseTask("Copy the keys", "🔑");
        UseTasks(home, kitchen, fridge, keys);
        var model = PlayModel(Calls(Fill(home, keys)), Says("One task goes into New home."));

        var result = await CreateHandler().Handle(new(_userId, OrganizeRequest), default);

        var item = result.Value.PendingOperations.Should().ContainSingle(result.Error).Which.Items.Should().ContainSingle().Which;
        item.EntityName.Should().Be("New home");
        Tree(item.SubItems).Should().Equal("moves Copy the keys", "stays Kitchen", "  stays Buy the fridge");
        model.Output("fill").Json().TryGetProperty("open_tasks_outside", out _).Should().BeFalse("each loose task has its place");
    }

    [Fact]
    public async Task Groups_TheResultNamesEachTaskThatStaysOutAndEachItemWithNoIcon()
    {
        var bills = LooseTask("Money", "💰");
        var rent = LooseTask("Pay the rent", parent: bills);
        var card = LooseTask("Pay the card");
        var late = LooseTask("Call the bank", date: Today.AddDays(-3));
        var tomorrow = LooseTask("Buy milk", date: Today.AddDays(1));
        var done = LooseTask("Old task");
        done.Log(Today).IsSuccess.Should().BeTrue();
        UseTasks(bills, rent, card, late, tomorrow, done);
        var model = PlayModel(Calls(Fill(bills, card)), Calls(Fill(bills, late, "again")), Says("Both go into Money."));

        var result = await CreateHandler().Handle(new(_userId, OrganizeRequest), default);

        result.IsSuccess.Should().BeTrue(result.Error);
        Words(model.Output("fill"), "open_tasks_outside").Should().ContainSingle().Which.Should().Contain("Call the bank");
        Words(model.Output("fill"), "items_with_no_icon").Should().ContainSingle().Which.Should().Contain("Pay the card");
        model.Output("again").Json().TryGetProperty("open_tasks_outside", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Groups_TheCardShowsTheTasksThatStayAlone()
    {
        var home = LooseTask("New home", "🏠");
        var fridge = LooseTask("Buy the fridge", parent: home);
        var keys = LooseTask("Copy the keys", "🔑");
        var late = LooseTask("Call the dentist", "🦷", date: Today.AddDays(-3));
        var today = LooseTask("Buy batteries");
        var tomorrow = LooseTask("Buy milk", date: Today.AddDays(1));
        UseTasks(home, fridge, keys, late, today, tomorrow);
        PlayModel(Calls(Fill(home, keys)), Says("5 items become 3."));

        var result = await CreateHandler().Handle(new(_userId, OrganizeRequest), default);

        var card = result.Value.PendingOperations.Should().ContainSingle(result.Error).Which;
        card.StaysAlone!.Select(task => (task.EntityId, task.Name, task.Emoji)).Should().Equal((late.Id, "Call the dentist", "🦷"), (today.Id, "Buy batteries", null));
    }

    [Fact]
    public async Task Groups_ACardThatGivesIconsNamesTheItemThatItForgets()
    {
        var home = LooseTask("New home", "🏠");
        var papers = LooseTask("Papers", parent: home);
        var contract = LooseTask("Sign the contract", parent: papers);
        var keys = LooseTask("Copy the keys", "🔑");
        UseTasks(home, papers, contract, keys);
        var model = PlayModel(Calls(Fill(home, keys)), Calls(Call("update_habit", "icon", new { habit_id = contract.Id, emoji = "✍️" })), Says("One task goes into New home."));

        (await CreateHandler().Handle(new(_userId, OrganizeRequest), default)).IsSuccess.Should().BeTrue();

        model.Output("fill").Json().TryGetProperty("items_with_no_icon", out _).Should().BeFalse("a request to fill one group changes nothing else");
        Words(model.Output("icon"), "items_with_no_icon").Should().ContainSingle().Which.Should().Contain("Papers");
    }

    [Fact]
    public async Task Groups_AGroupThatTheSameCallFillsKeepsItsPlaceInsideItsOwnGroup()
    {
        var home = LooseTask("New home", "🏠");
        var kitchen = LooseTask("Kitchen", "🍳", parent: home);
        var fridge = LooseTask("Buy the fridge", parent: kitchen);
        var keys = LooseTask("Copy the keys", "🔑");
        var sink = LooseTask("Pick the sink", "🚰");
        UseTasks(home, kitchen, fridge, keys, sink);
        PlayModel(Calls(Call("bulk_create_habits", "fill", new
        {
            habits = new[] { (home, keys), (kitchen, sink) }.Select(pair => new { title = pair.Item1.Title, habit_id = pair.Item1.Id, sub_habits = new[] { new { title = pair.Item2.Title, habit_id = pair.Item2.Id } } })
        })), Says("Both go into New home."));

        var result = await CreateHandler().Handle(new(_userId, OrganizeRequest), default);

        var items = result.Value.PendingOperations.Should().ContainSingle(result.Error).Which.Items!;
        Tree(items.Single(item => item.EntityId == home.Id).SubItems).Should().Equal("moves Copy the keys", "stays Kitchen", "  stays Buy the fridge");
        Tree(items.Single(item => item.EntityId == kitchen.Id).SubItems).Should().Equal("moves Pick the sink", "stays Buy the fridge");
    }

    [Fact]
    public async Task Groups_ANewGroupHoldsAGroupThatExistsWithItsOwnItems()
    {
        var videos = LooseTask("Videos", "🎬");
        var cut = LooseTask("Cut the first video", parent: videos);
        UseTasks(videos, cut);
        PlayModel(Calls(Call("bulk_create_habits", "make", new
        {
            habits = new[] { new { title = "Launch", emoji = "🚀", sub_habits = new object[] { new { title = "Videos", habit_id = videos.Id }, new { title = "Write the post", sub_habits = new[] { new { title = "Pick a picture" } } } } } }
        })), Says("Launch holds it all."));

        var result = await CreateHandler().Handle(new(_userId, "Put my videos and a new post in one group Launch"), default);

        Tree(result.Value.PendingOperations.Should().ContainSingle(result.Error).Which.Items!.Single().SubItems)
            .Should().Equal("moves Videos", "  stays Cut the first video", "new Write the post", "  new Pick a picture");
    }

    [Fact]
    public async Task Groups_AnItemThatTheSameCardDeletesDoesNotStayInItsGroup()
    {
        var home = LooseTask("New home", "🏠");
        var copy = LooseTask("Copy the keys", parent: home);
        var keys = LooseTask("Copy the keys", "🔑");
        UseTasks(home, copy, keys);
        PlayModel(Calls(Fill(home, keys), Call("bulk_delete_habits", "delete", new { habit_ids = new[] { copy.Id } })), Says("The copy goes."));

        var result = await CreateHandler().Handle(new(_userId, OrganizeRequest), default);

        var group = result.Value.PendingOperations.Should().ContainSingle(result.Error).Which.Items!.Single(item => item.EntityId == home.Id);
        Tree(group.SubItems).Should().Equal("moves Copy the keys");
    }

    private static AiToolCall Fill(Habit group, Habit item, string id = "fill") => Call("bulk_create_habits", id, new
    {
        habits = new[] { new { title = group.Title, habit_id = group.Id, sub_habits = new[] { new { title = item.Title, habit_id = item.Id } } } }
    });

    private Habit LooseTask(string title, string? emoji = null, Habit? parent = null, DateOnly? date = null) => Habit.Create(new HabitCreateParams(
        HabitSchedule.OneTime, _userId, title, null, null, date ?? Today, ParentHabitId: parent?.Id, Emoji: emoji)).Value;

    private void UseTasks(params Habit[] tasks)
    {
        UseHabits(tasks);
        _mediator.Send(Arg.Any<Orbit.Application.Chat.Tools.CheckChatCommandQuery>(), Arg.Any<CancellationToken>()).Returns(Result.Success());
    }

    private static IEnumerable<string> Tree(IReadOnlyList<PendingOperationSubItem>? items, string space = "") =>
        (items ?? []).SelectMany(item => Tree(item.SubItems, space + "  ").Prepend($"{space}{item.State} {item.Name}"));

    private static string[] Words(AiToolOutput output, string field) => [.. output.Json().GetProperty(field).EnumerateArray().Select(line => line.GetString()!)];
}
