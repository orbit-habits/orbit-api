using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>
/// The failed attempt r3 of the case owner-water-typed-answer-en-3 on api 785e13674
/// (thomasluizon/orbit-tickets#2895): a list that matched the request came after the last round, so the turn dropped it
/// and ended in an error reply.
/// </summary>
public partial class ProcessUserChatCommandHandlerTests
{
    private static List<ChatHistoryMessage> AskedTwiceAboutWater() =>
        [.. WaterExchange(false)[..3], new(ChatHistoryMessage.AssistantRole, "Which 2 Water - 710ml habits should I delete?")];

    private static (string, string, object) PlacedDelete(string[] actions, int[] places) =>
        ("delete", "bulk_delete_habits", new { request_actions = actions, same_title_places = places });

    private static (string, string, object) ItemRename(IEnumerable<Habit> habits, int[]? places = null) =>
        ("rename", "bulk_update_habits", new
        {
            request_actions = new[] { "delete", "edit" },
            same_title_places = places,
            items = habits.Select(habit => new { habit_id = habit.Id.ToString(), updates = new { title = RenameTitle } })
        });

    private static AiResponse DeleteWithNoRename() => ChangeList(null, false, PlacedDelete(["delete", "edit"], [5, 6]));

    private static AiResponse MatchingPair(Habit[] children, bool complete = true) =>
        ChangeList(null, complete, PlacedDelete(["delete", "edit"], [5, 6]), ItemRename(children[..4], [1, 2, 3, 4]));

    private static AiResponse PlainText() => Text("en") with { ConversationContext = new() };

    private static AiResponse HabitRead(string arguments = "{}") =>
        Calls(new AiToolCall("query_habits", "read", JsonDocument.Parse(arguments).RootElement));

    private QueryHabitsTool HabitReads() => new(_habitRepo, _userRepo, _userDateService, _scheduleLogReader);

    private Task<ChangeListRun> ReplayThirdAttemptAsync(Func<Habit[], AiResponse> last, bool trace = false) =>
        RunChangeListAsync("en",
            _ => ChangeList(null, false, ("delete", "bulk_delete_habits", new { request_actions = new[] { "delete" } })),
            children =>
            [
                DeleteWithNoRename(),
                DeleteWithNoRename(),
                ChangeList(null, true, DeleteChange("delete", children[..4]), ItemRename(children[4..])),
                PlainText(),
                last(children),
                Text("en")
            ],
            trace: trace, history: AskedTwiceAboutWater(), message: TypedAnswerEn, tools: HabitReads());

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
    public async Task SameTitleRepair_ThirdAttempt_AnIncompleteLastListIsNotHeld() =>
        await ShouldHoldNothingAsync(await ReplayThirdAttemptAsync(children => MatchingPair(children, complete: false)));

    [Fact]
    public async Task SameTitleRepair_ThirdAttempt_ATruncatedLastListIsNotHeld() =>
        await ShouldHoldNothingAsync(await ReplayThirdAttemptAsync(children => MatchingPair(children) with { IsTruncated = true }));

    [Fact]
    public async Task SameTitleRepair_ThirdAttempt_ALastResponseThatAlsoReadsIsNotHeld() =>
        await ShouldHoldNothingAsync(await ReplayThirdAttemptAsync(children =>
        {
            var pair = MatchingPair(children);
            var read = HabitRead(JsonSerializer.Serialize(new Dictionary<string, bool> { [TerminalWriteDirective.CompleteArgument] = true }));
            return pair with { ToolCalls = [.. pair.ToolCalls!, .. read.ToolCalls!] };
        }));

    [Fact]
    public async Task SameTitleRepair_ThirdAttempt_ALastResponseWithNoCallEndsTheTurn() =>
        await ShouldHoldNothingAsync(await ReplayThirdAttemptAsync(_ => PlainText()));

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
                question = "Which ones go?",
                about = children.Select(child => child.Id),
                several = true,
                allowFreeText = false
            }));
            var list = ChangeList(null, false, DeleteChange("delete", children[4..]));
            return list with { ToolCalls = [.. list.ToolCalls!, ask] };
        });

        await ShouldHoldNothingAsync(run);
        issued.Should().ContainSingle().Which.ReadDefinition().Questions!.Single().Prompt.Should().Be("Which ones go?");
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
                ChangeList(null, false, DeleteChange("delete", children[4..])), Text("en")],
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
