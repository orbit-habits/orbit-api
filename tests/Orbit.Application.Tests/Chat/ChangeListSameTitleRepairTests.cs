using FluentAssertions;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Models;
using Orbit.Application.Common;
using Orbit.Application.Tests.Chat;
using Orbit.Application.Tests.Common;
using Orbit.Domain.Common;
using NSubstitute;
using Orbit.Domain.Entities;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>
/// The two failed attempts of the case owner-water-typed-answer-en-3 on api 785e13674
/// (thomasluizon/orbit-tickets#2895): after the split check the preview deleted four habits where the person named two,
/// and a list that matched the request came after the last round, so the turn ended in an error reply.
/// </summary>
public partial class ProcessUserChatCommandHandlerTests
{
    private const string WaterQuestion = "Which 2 Water - 710ml habits should I delete?";

    private static List<ChatHistoryMessage> AskedTwiceAboutWater() =>
        [.. WaterExchange(false)[..3], new(ChatHistoryMessage.AssistantRole, WaterQuestion)];

    private static (string, string, object) PlacedDelete(string[] actions, int[] places) =>
        ("delete", "bulk_delete_habits", new { request_actions = actions, same_title_places = places });

    private static (string, string, object) ItemRename(IEnumerable<Habit> habits, int[]? places = null) =>
        ("rename", "bulk_update_habits", new
        {
            request_actions = new[] { "delete", "edit" },
            same_title_places = places,
            items = habits.Select(habit => new { habit_id = habit.Id.ToString(), updates = new { title = RenameTitle } })
        });

    private static AiResponse FirstDelete(params int[] places) =>
        ChangeList(null, false, PlacedDelete(["delete", "edit"], places));

    private static AiResponse FewerDeletes(Habit[] children) =>
        ChangeList(null, true, ItemRename(children[..2]), DeleteChange("delete", children[4..]));

    private static AiResponse ExchangedSplit(Habit[] children, bool complete = true) =>
        ChangeList(null, complete, PlacedDelete(["delete", "edit"], [1, 2, 3, 4]), ItemRename(children[4..]));

    private static AiResponse MatchingPair(Habit[] children) =>
        ChangeList(null, true, PlacedDelete(["delete", "edit"], [5, 6]), ItemRename(children[..4], [1, 2, 3, 4]));

    private static AiResponse PlainText() => Text("en") with { ConversationContext = new() };

    private Task<ChangeListRun> ReplayFirstAttemptAsync(Func<Habit[], AiResponse[]> after) =>
        RunChangeListAsync("en", _ => FirstDelete(1, 2, 3, 4),
            children => [FewerDeletes(children), ExchangedSplit(children), .. after(children)],
            history: AskedTwiceAboutWater(), message: TypedAnswerEn);

    private Task<ChangeListRun> ReplayThirdAttemptAsync(Func<Habit[], AiResponse> last,
        Func<Habit[], AiBlockAnswer>? blockAnswer = null) =>
        RunChangeListAsync("en",
            _ => ChangeList(null, false, ("delete", "bulk_delete_habits", new { request_actions = new[] { "delete" } })),
            children =>
            [
                FirstDelete(5, 6),
                FirstDelete(5, 6),
                ChangeList(null, true, DeleteChange("delete", children[..4]), ItemRename(children[4..])),
                PlainText(),
                last(children),
                Text("en")
            ],
            history: AskedTwiceAboutWater(), message: TypedAnswerEn, blockAnswer: blockAnswer);

    private static async Task ShouldOnlyAskAboutTheSetAsync(ChangeListRun run, List<IssuedAiBlock> issued)
    {
        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.Result.Value.AiMessage.Should().NotBe(NotPreparedFor("en"));
        run.Result.Value.PendingOperations.Should().BeNullOrEmpty();
        (await run.Store.GetAwaitingAsync(UserId)).Should().BeEmpty();
        issued.Should().ContainSingle().Which.ReadDefinition().Questions!.Single().Options!.Select(option => option.Id)
            .Should().Equal(run.Children.Select(child => child.Id.ToString()));
        ShouldAskWhichHabits(run);
    }

    [Fact]
    public async Task SameTitleRepair_FirstAttempt_MoreDeletesThanNamedAreRefusedAndTheCorrectedListIsHeld()
    {
        var run = await ReplayFirstAttemptAsync(children => [MatchingPair(children), Text("en")]);

        run.ToolResults.Select(CodesOf).Should().BeEquivalentTo(new[]
        {
            new[] { ChangeListCompiler.ActionMissing },
            new[] { ChangeListCompiler.CheckSplit },
            new[] { ChangeListCompiler.DeletesBeyondRequest }
        }, options => options.WithStrictOrdering());
        ShouldHoldTheWholeSplit(run);
    }

    [Fact]
    public async Task SameTitleRepair_FirstAttempt_AModelThatStopsAfterTheRefusalEndsInAQuestionCard()
    {
        var issued = CaptureIssuedBlocks();

        var run = await ReplayFirstAttemptAsync(_ => [PlainText(), Text("en")]);

        await ShouldOnlyAskAboutTheSetAsync(run, issued);
    }

    [Fact]
    public async Task SameTitleRepair_FirstAttempt_TheRefusedListJoinsNoLaterList()
    {
        var run = await ReplayFirstAttemptAsync(children =>
            [ChangeList(null, true, DeleteChange("delete", children[4..])), MatchingPair(children), Text("en")]);

        CodesOf(run.ToolResults[3]).Should().Equal([ChangeListCompiler.ActionMissing], "no rename of the refused list joins");
        ShouldHoldTheWholeSplit(run);
    }

    [Fact]
    public async Task SameTitleRepair_ThirdAttempt_TheListOfTheLastResponseIsHeld()
    {
        var run = await ReplayThirdAttemptAsync(MatchingPair);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        ShouldHoldTheWholeSplit(run);
        run.ToolResults.Should().HaveCount(5, "the last list runs with no further model call");
    }

    [Fact]
    public async Task SameTitleRepair_ThirdAttempt_AWrongLastListEndsInAQuestionCard()
    {
        var issued = CaptureIssuedBlocks();

        var run = await ReplayThirdAttemptAsync(children => ExchangedSplit(children));

        await ShouldOnlyAskAboutTheSetAsync(run, issued);
    }

    [Fact]
    public async Task SameTitleRepair_ThirdAttempt_AnIncompleteLastListIsNotHeld()
    {
        var issued = CaptureIssuedBlocks();

        var run = await ReplayThirdAttemptAsync(children => ExchangedSplit(children, complete: false));

        await ShouldOnlyAskAboutTheSetAsync(run, issued);
    }

    [Fact]
    public async Task SameTitleRepair_ThirdAttempt_AfterACardAnswerAWrongLastListStillEndsInAQuestionCard()
    {
        _unitOfWork.PassThroughTransactions<Result<PreparedAiBlockAnswer>>();
        var issued = CaptureIssuedBlocks();
        AiBlockAnswer Answer(Habit[] children)
        {
            var block = IssuedAiBlock.Create(UserId, new(AiBlockKinds.Question, string.Empty, [], [],
                Questions: [new AiQuestion("record", "multipleChoice", WaterQuestion,
                    [.. children.Select(child => new AiQuestionOption(child.Id.ToString(), child.Title))], false)]));
            _blockStore.GetAsync(block.Id, UserId, Arg.Any<CancellationToken>()).Returns(block);
            _blockStore.MarkAnsweredAsync(block.Id, UserId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
                .Returns(call => { block.MarkAnswered(call.ArgAt<DateTime>(2)); return true; });
            _blockStore.CheckpointAnswerAsync(block.Id, UserId, Arg.Any<DateTime>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(true);
            return new(block.Id, [], Answers: [new("record", [.. children[4..].Select(child => child.Id.ToString())])]);
        }

        var run = await ReplayThirdAttemptAsync(children => ExchangedSplit(children, complete: false), Answer);

        await ShouldOnlyAskAboutTheSetAsync(run, issued);
    }

    [Theory]
    [MemberData(nameof(ChangeListMixedKindsTests.OwnerWaterConversations), MemberType = typeof(ChangeListMixedKindsTests))]
    public void SameTitleRepair_NoOwnerWaterPhrasingNamesFewerDeletesThanTwo(List<string> messages) =>
        NamedDeleteCount.Of(messages).Should().Match(count => count == null || count >= 2);

    [Theory]
    [InlineData("delete two of them", 2)]
    [InlineData("keep the first 4, that means delete the last 2", 2)]
    [InlineData("ja respondi, isso significa q é pra excluir os 2 ultimos", 2)]
    [InlineData("eu falei: apaga os dois últimos", 2)]
    [InlineData("to com 7 na lista, tira dois e bota 1.18L nos outros", 2)]
    [InlineData("delete 2 water and 3 gym", 5)]
    [InlineData("delete my walk and delete 2 water", null)]
    [InlineData("delete them all", null)]
    [InlineData("don't delete 2 of them", null)]
    [InlineData("delete the 2nd one", null)]
    [InlineData("delete 710ml water", null)]
    [InlineData("delete 2 710ml water habits", null)]
    [InlineData("os 2 ultimos vc apaga, os 4 primeiros vc renomeia", null)]
    [InlineData("first 4", null)]
    public void SameTitleRepair_TheCountRightAfterADeleteWordIsTheNamedCount(string message, int? count) =>
        NamedDeleteCount.Of([message]).Should().Be(count);

    [Theory]
    [InlineData(2, "delete two of them", "first 4")]
    [InlineData(1, "delete two of them", "now delete one of them")]
    [InlineData(null, "delete two of them", "no, delete them all")]
    public void SameTitleRepair_TheNewestMessageWithADeleteWordNamesTheCount(int? count, params string[] messages) =>
        NamedDeleteCount.Of(messages).Should().Be(count);
}
