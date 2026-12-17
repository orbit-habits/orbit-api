using FluentAssertions;
using Orbit.Application.Chat;
using Orbit.Domain.Entities;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>
/// The one check of a list that splits the habits of one title (thomasluizon/orbit-tickets#2225). On staging the model sent
/// a list with one of the two actions, or with the counts of the two actions exchanged, and the preview held that list.
/// </summary>
public partial class ProcessUserChatCommandHandlerTests
{
    private static AiResponse Split(IEnumerable<Habit> deleted, IEnumerable<Habit> renamed) => (deleted.ToArray(), renamed.ToArray()) switch
    {
        ({ Length: 0 }, var edits) => ChangeList(null, true, RenameChange("rename", edits.Select(habit => (object)habit.Id))),
        (var deletes, { Length: 0 }) => ChangeList(null, true, DeleteChange("delete", deletes)),
        var (deletes, edits) => ChangeList(null, true, DeleteChange("delete", deletes), RenameChange("rename", edits.Select(habit => (object)habit.Id)))
    };

    private static void ShouldHoldTheWholeSplit(ChangeListRun run)
    {
        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        var preview = run.Result.Value.PendingOperations.Should().ContainSingle().Subject;
        preview.Items!.Where(item => item.Fields.Any(field => field.Field == "delete")).Select(item => item.EntityId)
            .Should().BeEquivalentTo(run.Children[4..].Select(child => child.Id));
        preview.Items!.Where(item => item.Fields.Any(field => field.Field == "title")).Select(item => item.EntityId)
            .Should().BeEquivalentTo(run.Children[..4].Select(child => child.Id));
    }

    [Theory]
    [InlineData("en", "delete-only", "deletes 2 (places 5, 6), edits 0 and leaves unchanged 4 (places 1, 2, 3, 4)")]
    [InlineData("pt-BR", "delete-only", "deletes 2 (places 5, 6), edits 0 and leaves unchanged 4 (places 1, 2, 3, 4)")]
    [InlineData("en", "rename-only", "deletes 0, edits 4 (places 1, 2, 3, 4) and leaves unchanged 2 (places 5, 6)")]
    [InlineData("pt-BR", "exchanged", "deletes 4 (places 1, 2, 3, 4), edits 2 (places 5, 6) and leaves unchanged 0")]
    public async Task ChangeListSplit_APartOfTheSplitIsCheckedOnceAndTheCorrectedListIsHeld(string language, string first, string counts)
    {
        var run = await RunChangeListAsync(language, children => first switch
        {
            "delete-only" => Split(children[4..], []),
            "rename-only" => Split([], children[..4]),
            _ => Split(children[..4], children[4..])
        }, children => [Split(children[4..], children[..4]), Text(language)],
            message: first == "delete-only" ? DeleteOnlyMessage(language) : null);

        ShouldHoldTheWholeSplit(run);
        run.ToolResults.Should().ContainSingle();
        var error = run.ToolResults[0].SelectMany(ErrorsOf).Distinct().Should().ContainSingle().Subject;
        error.Code.Should().Be(ChangeListCompiler.CheckSplit);
        error.Message.Should().Contain("Of the 6 habits titled \"Water - 710ml\"").And.Contain(counts);
        (await run.Store.GetAwaitingAsync(UserId)).Should().ContainSingle("the checked list left no preview");
    }

    [Fact]
    public async Task ChangeListSplit_TheSameListSentAgainIsHeld()
    {
        var run = await RunChangeListAsync("en", children => Split(children[4..], []), children => [Split(children[4..], []), Text("en")],
            message: DeleteOnlyMessage("en"));

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.Result.Value.PendingOperations.Should().ContainSingle().Subject.Items!.Select(item => item.EntityId)
            .Should().BeEquivalentTo(run.Children[4..].Select(child => child.Id));
    }

    [Fact]
    public async Task ChangeListSplit_ATextReplyAfterTheCheckGetsOneCorrectiveRound()
    {
        var run = await RunChangeListAsync("en", children => Split(children[4..], []),
            children => [Text("en") with { ConversationContext = new() }, Split(children[4..], children[..4]), Text("en")]);

        ShouldHoldTheWholeSplit(run);
    }

    [Fact]
    public async Task ChangeListSplit_TheCheckLeavesTheRepairRoundOfAFailedList()
    {
        var run = await RunChangeListAsync("en", children => Split(children[4..], []),
            children => [ChangeList(null, true, DeleteChange("delete", children[4..]), RenameChange("rename", [OneCharacterOff(children[0].Id)])),
                Split(children[4..], children[..4]), Text("en")]);

        ShouldHoldTheWholeSplit(run);
    }

    [Fact]
    public async Task ChangeListSplit_AWholeSplitAndAWholeSetNeedNoCheck()
    {
        var split = await RunChangeListAsync("en", children => Split(children[4..], children[..4]), _ => [Text("en")]);
        split.ToolResults.Should().BeEmpty();
        ShouldHoldTheWholeSplit(split);
    }

    [Fact]
    public async Task ChangeListSplit_AnEditThatAlsoNamesTheDeletedRecordsKeepsTheOtherRecords()
    {
        var run = await RunChangeListAsync("en", children => Split(children[4..], children), _ => [Text("en")]);

        run.ToolResults.Should().BeEmpty("an edit of a deleted record changes nothing");
        ShouldHoldTheWholeSplit(run);
    }
}
