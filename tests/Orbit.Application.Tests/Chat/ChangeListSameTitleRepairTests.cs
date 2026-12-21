using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Models;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Application.Tests.Chat;
using Orbit.Application.Tests.Common;
using Orbit.Domain.Common;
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
    private User WithLastWeeklyMessage()
    {
        var user = _userRepo.GetByIdAsync(UserId, default).Result!;
        user.GrantLifetimePro();
        for (var index = 0; index < 49; index++)
            user.IncrementAiMessageCount(Today);
        return user;
    }

    /// <summary>
    /// "Delete the first 2 and the last 2" names 4 records in two parts. The model states the 4 with the words that give
    /// it, so the server holds the whole selection with no phrase of its own to read.
    /// </summary>
    [Theory]
    [InlineData("en", "Delete the first 2 and the last 2 Water - 710ml habits", "the first 2 and the last 2")]
    [InlineData("pt-BR", "Apague os dois primeiros e os dois últimos Water - 710ml", "os dois primeiros e os dois últimos")]
    public async Task ChangeListSameTitleRepairTests_BothEndsFitInTheLastWeeklyMessage(string language, string message, string words)
    {
        User? user = null;
        AiResponse BothEnds(Habit[] habits) =>
            ChangeList(null, true, CountedDelete([.. habits[..2], .. habits[4..]], count: 4, words: words));

        var run = await RunChangeListAsync(language, BothEnds, habits => [BothEnds(habits), Text(language)],
            arrange: (_, _) => user = WithLastWeeklyMessage(), message: message, realPayGate: true);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.ToolResults.SelectMany(CodesOf).Should().Equal(ChangeListCompiler.CheckSplit);
        var preview = run.Result.Value.PendingOperations.Should().ContainSingle().Which;
        preview.Items!.Select(item => item.EntityId).Should().BeEquivalentTo(
            new[] { run.Children[0].Id, run.Children[1].Id, run.Children[4].Id, run.Children[5].Id });
        user!.GetAiMessagesUsedForQuota(Today).Should().Be(50);
    }

    /// <summary>
    /// A list that deletes more than its stated number, that states no number for some of the habits of a title, or
    /// whose words are in no message of the person ends in a question card. The number is not certain, so the turn
    /// gives back its message for the answer.
    /// </summary>
    [Theory]
    [InlineData("en", "Delete the first 2 and the last 2 Water - 710ml habits", ChangeListCompiler.DeletesBeyondRequest)]
    [InlineData("pt-BR", "Apague os dois primeiros e os dois últimos Water - 710ml", ChangeListCompiler.DeletesBeyondRequest)]
    [InlineData("en", "Delete some of my Water - 710ml habits", ChangeListCompiler.DeleteCountMissing)]
    [InlineData("pt-BR", "Apague alguns dos meus Water - 710ml", ChangeListCompiler.DeleteCountMissing)]
    [InlineData("en", "Clean up my Water - 710ml habits", ChangeListCompiler.CountWordsNotFound)]
    [InlineData("pt-BR", "Arruma meus Water - 710ml", ChangeListCompiler.CountWordsNotFound)]
    public async Task ChangeListSameTitleRepairTests_AnUncertainDeleteCardLeavesTheLastWeeklyMessageForTheAnswer(
        string language, string message, string code)
    {
        var issued = CaptureIssuedBlocks();
        User? user = null;
        AiResponse Refused(Habit[] habits) => ChangeList(null, true, code switch
        {
            ChangeListCompiler.DeletesBeyondRequest => CountedDelete(habits, count: 4, words: message),
            ChangeListCompiler.DeleteCountMissing => DeleteChange("delete", habits[4..], stated: false),
            _ => CountedDelete(habits[4..], language)
        });

        var run = await RunChangeListAsync(language, Refused, habits => [Refused(habits), Refused(habits), PlainText(), Text(language)],
            arrange: (_, _) => user = WithLastWeeklyMessage(), message: message, realPayGate: true);

        run.ToolResults.SelectMany(CodesOf).Should().EndWith(code)
            .And.OnlyContain(item => item == code || item == ChangeListCompiler.CheckSplit || item == ChangeListCompiler.AskNeeded);
        await ShouldOnlyAskAboutTheSetAsync(run, issued, language);
        user!.GetAiMessagesUsedForQuota(Today).Should().Be(49);
        run.Result.Value.MessageAllowanceConsumed.Should().BeFalse();
        var answer = await CreateRealPayGate(user).TryConsumeAiMessage(UserId, _unitOfWork);
        answer.IsSuccess.Should().BeTrue(answer.Error);
        user.GetAiMessagesUsedForQuota(Today).Should().Be(50);
    }

    /// <summary>A card after lists that were refused for another reason than the delete number counts the message.</summary>
    [Fact]
    public async Task ChangeListSameTitleRepairTests_ACardAfterOtherRefusalsUsesTheMessage()
    {
        var issued = CaptureIssuedBlocks();
        User? user = null;
        var empty = ChangeList(null, false, ("delete", "bulk_delete_habits", new { request_actions = new[] { "delete" } }));

        var run = await RunChangeListAsync("en", _ => empty,
            _ => [HabitRead(), HabitRead(), HabitRead(), HabitRead(), PlainText(), Text("en")],
            arrange: (_, _) => user = WithLastWeeklyMessage(), history: AskedTwiceAboutWater(), message: TypedAnswerEn,
            realPayGate: true, tools: HabitReads());

        await ShouldOnlyAskAboutTheSetAsync(run, issued);
        user!.GetAiMessagesUsedForQuota(Today).Should().Be(50);
        run.Result.Value.MessageAllowanceConsumed.Should().BeTrue();
    }

    [Fact]
    public async Task ChangeListSameTitleRepairTests_CardSelectionSupersedesAnOlderCount()
    {
        _unitOfWork.PassThroughTransactions<Result<PreparedAiBlockAnswer>>();
        const string older = "Delete one Water - 710ml and rename the others to Water - 1.18L";
        var run = await RunChangeListAsync("en", habits => ChangeList(null, true,
                CountedDelete(habits[4..], count: 1, words: "Delete one Water - 710ml"), ItemRename(habits[..4], [1, 2, 3, 4])),
            _ => [Text("en")], history: [new(ChatHistoryMessage.UserRole, older)], message: "Answer", blockAnswer: LastTwoChosen);

        ShouldHoldTheWholeSplit(run);
    }

    private static List<ChatHistoryMessage> AskedTwiceAboutWater() =>
        [.. WaterExchange(false)[..3], new(ChatHistoryMessage.AssistantRole, "Which 2 Water - 710ml habits should I delete?")];

    /// <summary>The words of the owner-water request that name the delete number, in each language of the replays.</summary>
    private static string TwoOfThem(string language = "en") => language == "en" ? "delete two of them" : "deleta dois desses";

    private static object[] TwoWaterDeletes(string language = "en", int count = 2, string? words = null) =>
        [new { title = "Water - 710ml", count, words = words ?? TwoOfThem(language) }];

    private static (string, string, object) PlacedDelete(string[] actions, int[] places, string language = "en") =>
        ("delete", "bulk_delete_habits", new
        {
            request_actions = actions,
            same_title_places = places,
            delete_counts = TwoWaterDeletes(language)
        });

    private static (string, string, object) CountedDelete(IEnumerable<Habit> habits, string language = "en", int count = 2,
        string? words = null) =>
        ("delete", "bulk_delete_habits", new
        {
            habit_ids = habits.Select(habit => habit.Id.ToString()),
            delete_counts = TwoWaterDeletes(language, count, words)
        });

    private static (string, string, object) ItemRename(IEnumerable<Habit> habits, int[]? places = null) =>
        ("rename", "bulk_update_habits", new
        {
            request_actions = new[] { "delete", "edit" },
            same_title_places = places,
            items = habits.Select(habit => new { habit_id = habit.Id.ToString(), updates = new { title = RenameTitle } })
        });

    private static AiResponse DeleteWithNoRename() => ChangeList(null, false, PlacedDelete(["delete", "edit"], [5, 6]));

    private static AiResponse MatchingPair(Habit[] children, bool complete = true, string language = "en") =>
        ChangeList(null, complete, PlacedDelete(["delete", "edit"], [5, 6], language), ItemRename(children[..4], [1, 2, 3, 4]));

    private static AiResponse PlainText() => Text("en") with { ConversationContext = new() };

    private static AiResponse HabitRead(string arguments = "{}") =>
        Calls(new AiToolCall("query_habits", "read", JsonDocument.Parse(arguments).RootElement));

    private QueryHabitsTool HabitReads() => new(_habitRepo, _userRepo, _userDateService, _scheduleLogReader);

    private static AiResponse FewerDeletes(Habit[] children, string language = "en") =>
        ChangeList(null, true, ItemRename(children[..2]), CountedDelete(children[4..], language));

    /// <summary>The renames differ, so the server cannot complete the edit of the other habits.</summary>
    private static AiResponse UnevenRename(Habit[] children, string language = "en") =>
        ChangeList(null, true, ("rename", "bulk_update_habits", new
        {
            request_actions = new[] { "delete", "edit" },
            items = children[..2].Select((habit, index) => new { habit_id = habit.Id.ToString(), updates = new { title = index == 0 ? RenameTitle : RenameTitle + "." } })
        }), CountedDelete(children[4..], language));

    private static AiResponse ExchangedSplit(Habit[] children, bool complete = true, string language = "en") =>
        ChangeList(null, complete, PlacedDelete(["delete", "edit"], [1, 2, 3, 4], language), ItemRename(children[4..]));

    /// <summary>
    /// Attempt r1 as a model sends it with the stated delete number: it states the two deletes of the request, and its
    /// third list still deletes the first four.
    /// </summary>
    private Task<ChangeListRun> ReplayFirstAttemptAsync(Func<Habit[], AiResponse[]> after, string language = "en") =>
        RunChangeListAsync(language, _ => ChangeList(null, false, PlacedDelete(["delete", "edit"], [1, 2, 3, 4], language)),
            children => [UnevenRename(children, language), ExchangedSplit(children, language: language), .. after(children)],
            history: language == "en" ? AskedTwiceAboutWater() : [.. WaterExchange(true)],
            message: language == "en" ? TypedAnswerEn : TypedAnswerPt);

    private static async Task ShouldOnlyAskAboutTheSetAsync(ChangeListRun run, List<IssuedAiBlock> issued, string language = "en")
    {
        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.Result.Value.AiMessage.Should().NotBe(NotPreparedFor(language))
            .And.NotBe(ErrorCopy.Resolve("chat.answer.serverError", language != "en"));
        run.Result.Value.PendingOperations.Should().BeNullOrEmpty();
        run.Result.Value.Actions.Should().NotContain(action => action.Status == ActionStatus.Failed);
        (await run.Store.GetAwaitingAsync(UserId)).Should().BeEmpty();
        issued.Should().ContainSingle().Which.ReadDefinition().Questions!.Single().Options!.Select(option => option.Id)
            .Should().Equal(run.Children.Select(child => child.Id.ToString()));
        ShouldAskWhichHabits(run);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("pt-BR")]
    public async Task SameTitleRepair_FirstAttempt_MoreDeletesThanNamedAreRefusedAndTheCorrectedListIsHeld(string language)
    {
        var run = await ReplayFirstAttemptAsync(children => [MatchingPair(children, language: language), Text(language)], language);

        run.ToolResults.Select(CodesOf).Should().BeEquivalentTo(new[]
        {
            new[] { ChangeListCompiler.ActionMissing },
            new[] { ChangeListCompiler.CheckSplit },
            new[] { ChangeListCompiler.DeletesBeyondRequest }
        }, options => options.WithStrictOrdering());
        ShouldHoldTheWholeSplit(run);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("pt-BR")]
    public async Task SameTitleRepair_FirstAttempt_AModelThatStopsAfterTheRefusalEndsInAQuestionCard(string language)
    {
        var issued = CaptureIssuedBlocks();

        var run = await ReplayFirstAttemptAsync(_ => [PlainText(), Text(language)], language);

        await ShouldOnlyAskAboutTheSetAsync(run, issued, language);
    }

    [Fact]
    public async Task SameTitleRepair_FirstAttempt_TheRefusedListJoinsNoLaterList()
    {
        var run = await ReplayFirstAttemptAsync(children =>
            [ChangeList(null, true, CountedDelete(children[4..])), MatchingPair(children), Text("en")]);

        CodesOf(run.ToolResults[3]).Should().Equal([ChangeListCompiler.ActionMissing], "no rename of the refused list joins");
        ShouldHoldTheWholeSplit(run);
    }

    [Fact]
    public async Task SameTitleRepair_ThirdAttempt_AWrongLastListEndsInAQuestionCard()
    {
        var issued = CaptureIssuedBlocks();

        var run = await ReplayThirdAttemptAsync(children => ExchangedSplit(children));

        await ShouldOnlyAskAboutTheSetAsync(run, issued);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("pt-BR")]
    public async Task SameTitleRepair_ARenameOfSomeOfTheOtherHabitsIsCompletedAndHeld(string language)
    {
        var run = await RunChangeListAsync(language, children => FewerDeletes(children, language), _ => [Text(language)],
            history: language == "en" ? AskedTwiceAboutWater() : [.. WaterExchange(true)],
            message: language == "en" ? TypedAnswerEn : TypedAnswerPt);

        ShouldHoldTheWholeSplit(run);
    }

    /// <summary>The answer of a card about the six habits that chose the last two.</summary>
    private AiBlockAnswer LastTwoChosen(Habit[] children)
    {
        var block = IssuedAiBlock.Create(UserId, new(AiBlockKinds.Question, string.Empty, [], [],
            Questions: [new AiQuestion("record", "multipleChoice", "Which 2 Water - 710ml habits should I delete?",
                [.. children.Select(child => new AiQuestionOption(child.Id.ToString(), child.Title))], false)]));
        _blockStore.GetAsync(block.Id, UserId, Arg.Any<CancellationToken>()).Returns(block);
        _blockStore.MarkAnsweredAsync(block.Id, UserId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(call => { block.MarkAnswered(call.ArgAt<DateTime>(2)); return true; });
        _blockStore.CheckpointAnswerAsync(block.Id, UserId, Arg.Any<DateTime>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(true);
        _blockStore.ReleaseAnswerAsync(block.Id, UserId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns(true);
        return new(block.Id, [], Answers: [new("record", [.. children[4..].Select(child => child.Id.ToString())])]);
    }

    /// <summary>
    /// A turn with no refused list owes no card after a card answer: a provider failure or one more call on its last
    /// round fails the turn, so the answer opens again and its message is refunded.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SameTitleRepair_ACardAnswerThatFailsOnTheLastRoundIsRefundedAndAsksNothing(bool providerFails)
    {
        _unitOfWork.PassThroughTransactions<Result<PreparedAiBlockAnswer>>();
        var issued = CaptureIssuedBlocks();
        User? user = null;
        AiResponse RefusedAsk(Habit[] children) => Calls(new AiToolCall("ask", "ask", JsonSerializer.SerializeToElement(new
        {
            form = "choice",
            missing_input = "record_selection",
            question = "Which two should I delete?",
            about = new[] { children[0].Id, children[0].Id },
            several = true,
            allowFreeText = false
        })));

        var run = await RunChangeListAsync("en", _ => HabitRead(),
            children => [HabitRead(), HabitRead(), HabitRead(), RefusedAsk(children),
                .. providerFails ? [] : new[] { HabitRead() }],
            arrange: (_, _) =>
            {
                user = _userRepo.GetByIdAsync(UserId, default).Result!;
                user.GrantLifetimePro();
            },
            message: "Answer", blockAnswer: LastTwoChosen, realPayGate: true,
            thenFails: providerFails ? ErrorMessages.AiUnavailable : null, tools: HabitReads());

        run.Result.IsFailure.Should().BeTrue(run.Result.IsSuccess ? run.Result.Value.AiMessage : null);
        run.Result.ErrorCode.Should().Be(ErrorMessages.AiUnavailable.Code);
        run.ToolResults.Should().HaveCount(5);
        issued.Should().BeEmpty();
        user!.AiMessagesLocalDate.Should().Be(Today, "the answer reserved a message");
        user.GetAiMessagesUsedForQuota(Today).Should().Be(0, "the failed answer gives it back");
        await _blockStore.Received().ReleaseAnswerAsync(Arg.Any<Guid>(), UserId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SameTitleRepair_ThirdAttempt_AfterACardAnswerAWrongLastListStillEndsInAQuestionCard()
    {
        _unitOfWork.PassThroughTransactions<Result<PreparedAiBlockAnswer>>();
        var issued = CaptureIssuedBlocks();
        var run = await ReplayThirdAttemptAsync(children => ExchangedSplit(children, complete: false), blockAnswer: LastTwoChosen);

        await ShouldOnlyAskAboutTheSetAsync(run, issued);
    }

    /// <summary>
    /// The lists of a spent turn can name no record, and a typed answer can name no title. The message that named the
    /// title then says what to ask about.
    /// </summary>
    [Fact]
    public async Task SameTitleRepair_ASpentTurnOfEmptyListsAsksAboutTheTitleOfAnEarlierMessage()
    {
        var issued = CaptureIssuedBlocks();
        var empty = ChangeList(null, false, ("delete", "bulk_delete_habits", new { request_actions = new[] { "delete" } }));

        var run = await RunChangeListAsync("en", _ => empty,
            _ => [HabitRead(), HabitRead(), HabitRead(), HabitRead(), PlainText(), Text("en")],
            history: AskedTwiceAboutWater(), message: TypedAnswerEn, tools: HabitReads());

        await ShouldOnlyAskAboutTheSetAsync(run, issued);
    }

    private Task<ChangeListRun> ReplayThirdAttemptAsync(Func<Habit[], AiResponse> last, bool trace = false,
        Func<Habit[], AiBlockAnswer>? blockAnswer = null) =>
        RunChangeListAsync("en",
            _ => ChangeList(null, false, ("delete", "bulk_delete_habits", new { request_actions = new[] { "delete" } })),
            children =>
            [
                DeleteWithNoRename(),
                DeleteWithNoRename(),
                ChangeList(null, true, CountedDelete(children[..4]), ItemRename(children[4..])),
                PlainText(),
                last(children),
                Text("en")
            ],
            trace: trace, history: AskedTwiceAboutWater(), message: TypedAnswerEn, blockAnswer: blockAnswer, tools: HabitReads());

    private Task<ChangeListRun> RunToTheRoundLimitAsync(Func<Habit[], AiResponse> first, Func<Habit[], AiResponse> last,
        params string[]? flags) =>
        RunChangeListAsync("en", first,
            children => [HabitRead(), HabitRead(), HabitRead(), HabitRead(), last(children), Text("en")],
            arrange: flags is { Length: > 0 }
                ? (_, _) => _featureFlagService.GetEnabledKeysForUserAsync(UserId, Arg.Any<CancellationToken>()).Returns(flags)
                : null,
            tools: HabitReads());

    private static async Task ShouldHoldNothingAsync(ChangeListRun run)
    {
        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.Result.Value.PendingOperations.Should().BeNullOrEmpty();
        (await run.Store.GetAwaitingAsync(UserId)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SameTitleRepair_ThirdAttempt_TheListOfTheLastResponseIsHeld(bool traced)
    {
        var run = await ReplayThirdAttemptAsync(children => MatchingPair(children), traced);

        ShouldHoldTheWholeSplit(run);
        run.ToolResults.Should().HaveCount(5, "the last list runs with no further model call");
    }

    [Fact]
    public async Task SameTitleRepair_ThirdAttempt_AnIncompleteLastListIsNotHeld()
    {
        var issued = CaptureIssuedBlocks();

        var run = await ReplayThirdAttemptAsync(children => MatchingPair(children, complete: false));

        await ShouldOnlyAskAboutTheSetAsync(run, issued);
    }

    [Fact]
    public async Task SameTitleRepair_ThirdAttempt_ATruncatedLastListIsNotHeld()
    {
        var issued = CaptureIssuedBlocks();

        var run = await ReplayThirdAttemptAsync(children => MatchingPair(children) with { IsTruncated = true });

        await ShouldOnlyAskAboutTheSetAsync(run, issued);
    }

    [Fact]
    public async Task SameTitleRepair_ThirdAttempt_ALastResponseThatAlsoReadsIsNotHeld() =>
        await ShouldHoldNothingAsync(await ReplayThirdAttemptAsync(children =>
        {
            var pair = MatchingPair(children);
            var read = HabitRead(JsonSerializer.Serialize(new Dictionary<string, bool> { [TerminalWriteDirective.CompleteArgument] = true }));
            return pair with { ToolCalls = [.. pair.ToolCalls!, .. read.ToolCalls!] };
        }));

    [Fact]
    public async Task SameTitleRepair_ThirdAttempt_ALastResponseWithNoCallEndsTheTurn()
    {
        var issued = CaptureIssuedBlocks();

        var run = await ReplayThirdAttemptAsync(_ => PlainText());

        await ShouldOnlyAskAboutTheSetAsync(run, issued);
    }

    [Fact]
    public async Task SameTitleRepair_ARefusedListAtTheRoundLimitMakesNoFurtherModelCall()
    {
        var run = await RunToTheRoundLimitAsync(_ => DeleteWithNoRename(),
            _ => ChangeList(null, true, RenameChange("rename", [Guid.NewGuid()])));

        await ShouldHoldNothingAsync(run);
        run.ToolResults.Should().HaveCount(5);
    }

    [Fact]
    public async Task SameTitleRepair_AnAskAtTheRoundLimitIssuesItsCard()
    {
        var issued = CaptureIssuedBlocks();

        var run = await RunToTheRoundLimitAsync(_ => DeleteWithNoRename(), children =>
        {
            var ask = new AiToolCall("ask", "ask", JsonSerializer.SerializeToElement(new
            {
                form = "choice",
                missing_input = "record_selection",
                question = "Which two should I delete?",
                about = children.Select(child => child.Id),
                several = true,
                allowFreeText = false
            }));
            var list = ChangeList(null, false, CountedDelete(children[4..]));
            return list with { ToolCalls = [.. list.ToolCalls!, ask] };
        });

        await ShouldHoldNothingAsync(run);
        run.Result.Value.AiMessage.Should().NotBe(NotPreparedFor("en"))
            .And.NotBe(ErrorCopy.Resolve("chat.answer.serverError", false));
        issued.Should().ContainSingle().Which.ReadDefinition().Questions!.Single().Prompt.Should().Be("Which two should I delete?");
        run.ToolResults.Should().HaveCount(5);
    }

    [Fact]
    public async Task SameTitleRepair_ARefusedAskAtTheRoundLimitMakesNoFurtherModelCall()
    {
        var run = await RunToTheRoundLimitAsync(_ => DeleteWithNoRename(),
            _ => Calls(new AiToolCall("ask", "ask", JsonDocument.Parse("{}").RootElement)));

        await ShouldHoldNothingAsync(run);
        run.ToolResults.Should().HaveCount(5);
    }

    [Fact]
    public async Task SameTitleRepair_ARefusedListOfTheLastRoundStillGetsItsRepair()
    {
        var run = await RunChangeListAsync("en", _ => DeleteWithNoRename(),
            children => [HabitRead(), HabitRead(), HabitRead(), DeleteWithNoRename(), MatchingPair(children), Text("en")],
            tools: HabitReads());

        ShouldHoldTheWholeSplit(run);
        run.ToolResults.Should().HaveCount(5);
    }

    [Fact]
    public async Task SameTitleRepair_AnIncompleteListOfTheLastRoundStillGetsItsNextCall()
    {
        var run = await RunChangeListAsync("en", _ => HabitRead(),
            children => [HabitRead(), HabitRead(), HabitRead(),
                ChangeList(null, false, CountedDelete(children[4..], words: "delete 2")), Text("en")],
            message: DeleteOnlyMessage("en"), tools: HabitReads());

        run.ToolResults.Should().HaveCount(5);
    }

    [Fact]
    public async Task SameTitleRepair_ATurnThatStopsBeforeTheRoundLimitRunsNoLastList()
    {
        var run = await RunChangeListAsync("en", _ => DeleteWithNoRename(), children =>
            [MatchingPair(children) with { RequestBudgetTokenCount = AppConstants.MaxAiRequestTotalTokens + 1 }, Text("en")]);

        (await run.Store.GetAwaitingAsync(UserId)).Should().BeEmpty();
        run.ToolResults.Should().ContainSingle();
    }

    [Fact]
    public async Task SameTitleRepair_ATurnWithNoRefusedListRunsNoLastList() =>
        await ShouldHoldNothingAsync(await RunToTheRoundLimitAsync(_ => HabitRead(), children => MatchingPair(children)));

    [Fact]
    public async Task SameTitleRepair_ATurnOffTheChangePlanPathRunsNoLastList() =>
        await ShouldHoldNothingAsync(await RunToTheRoundLimitAsync(_ => HabitRead(), children => MatchingPair(children),
            FeatureFlagKeys.AiBlockFirst));
}
