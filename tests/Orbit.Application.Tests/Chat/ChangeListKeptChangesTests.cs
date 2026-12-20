using FluentAssertions;
using Orbit.Application.Chat;
using Orbit.Domain.Entities;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>
/// The changes of an incomplete list join the next list that leaves them out (thomasluizon/orbit-tickets#2708). On staging
/// the model sent one action, got <c>check_split</c> or <c>action_missing</c>, and then sent the other action alone, so the
/// preview held half of the request or the turn ended with no preview.
/// </summary>
public partial class ProcessUserChatCommandHandlerTests
{
    private static AiResponse DeleteLastTwo(Habit[] children, params string[] actions) => ChangeList(null, true,
        ("delete", "bulk_delete_habits", new { request_actions = actions, habit_ids = children[4..].Select(child => child.Id.ToString()), delete_counts = OwnCount(children[4..]) }));

    private static AiResponse RenameOnly(IEnumerable<Habit> habits, params string[] actions) => ChangeList(null, true,
        ("rename", "bulk_update_habits", new
        {
            request_actions = actions,
            filter = new { habit_ids = habits.Select(habit => habit.Id.ToString()) },
            updates = new { title = RenameTitle }
        }));

    private static string[] CodesOf(IReadOnlyList<AiToolCallResult> results) =>
        [.. results.SelectMany(ErrorsOf).Select(error => error.Code).Distinct()];

    [Theory]
    [InlineData("en", false)]
    [InlineData("pt-BR", true)]
    public async Task ChangeListKept_TheOtherActionAloneAfterTheSplitCheckHoldsBoth(string language, bool renameFirst)
    {
        var run = await RunChangeListAsync(language,
            children => renameFirst ? RenameOnly(children[..4], "edit") : DeleteLastTwo(children, "delete"),
            children => [renameFirst ? DeleteLastTwo(children, "delete") : RenameOnly(children[..4], "edit"), Text(language)],
            message: renameFirst ? null : DeleteOnlyMessage(language));

        CodesOf(run.ToolResults.Should().ContainSingle().Subject).Should().Equal(ChangeListCompiler.CheckSplit);
        ShouldHoldTheWholeSplit(run);
        (await run.Store.GetAwaitingAsync(UserId)).Should().ContainSingle();
    }

    [Theory]
    [InlineData("en")]
    [InlineData("pt-BR")]
    public async Task ChangeListKept_EachActionAloneThatDeclaresBothHoldsBoth(string language)
    {
        var run = await RunChangeListAsync(language, children => DeleteLastTwo(children, "delete", "edit"),
            children => [RenameOnly(children[..4], "delete", "edit"), Text(language)]);

        CodesOf(run.ToolResults.Should().ContainSingle().Subject).Should().Equal(ChangeListCompiler.ActionMissing);
        ShouldHoldTheWholeSplit(run);
    }

    [Fact]
    public async Task ChangeListKept_TheSplitCheckThenAMissingActionThenTheOtherActionHoldsBoth()
    {
        var run = await RunChangeListAsync("pt-BR", children => DeleteLastTwo(children, "delete"),
            children => [DeleteLastTwo(children, "delete", "edit"), RenameOnly(children[..4], "delete", "edit"), Text("pt-BR")],
            message: DeleteOnlyMessage("pt-BR"));

        ShouldHoldTheWholeSplit(run);
    }

    [Fact]
    public async Task ChangeListKept_TheSameIncompleteListTwiceLeavesOneRepairRound()
    {
        var run = await RunChangeListAsync("en", children => DeleteLastTwo(children, "delete", "edit"),
            children => [DeleteLastTwo(children, "delete", "edit"), RenameOnly(children[..4], "edit"), Text("en")]);

        ShouldHoldTheWholeSplit(run);
    }

    [Fact]
    public async Task ChangeListKept_TheSameIncompleteListThreeTimesHoldsNothing()
    {
        var run = await RunChangeListAsync("en", children => DeleteLastTwo(children, "delete", "edit"),
            children => [DeleteLastTwo(children, "delete", "edit"), DeleteLastTwo(children, "delete", "edit"),
                DeleteLastTwo(children, "delete", "edit"), Text("en")]);

        run.ToolResults.Should().HaveCount(3);
        run.Result.Value.PendingOperations.Should().BeNullOrEmpty();
        ShouldAskWhichHabits(run);
    }

    [Fact]
    public async Task ChangeListKept_ADeleteStaysWhileTheOtherActionIsCorrected()
    {
        var run = await RunChangeListAsync("en", children => DeleteLastTwo(children, "delete", "edit"),
            children => [ChangeList(null, true, RenameChange("rename", [OneCharacterOff(children[0].Id)])),
                RenameOnly(children[..4], "edit"), Text("en")]);

        ShouldHoldTheWholeSplit(run);
    }

    [Fact]
    public async Task ChangeListKept_ARenameOfTheRecordsToDeleteReplacesTheDelete()
    {
        var run = await RunChangeListAsync("en", children => DeleteLastTwo(children, "delete"),
            children => [RenameOnly(children, "edit"), Text("en")]);

        var items = run.Result.Value.PendingOperations.Should().ContainSingle().Subject.Items!;
        items.Select(item => item.EntityId).Should().BeEquivalentTo(run.Children.Select(child => child.Id));
        items.SelectMany(item => item.Fields).Should().NotContain(field => field.Field == "delete");
    }
}
