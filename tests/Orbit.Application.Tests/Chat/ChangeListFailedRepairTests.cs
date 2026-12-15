using FluentAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Domain.Entities;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>
/// A change list that failed leaves the change owed (thomasluizon/orbit-tickets#2225). On staging the model sent a log with
/// shortened IDs, or with a filter beside the IDs, read the errors and ended the turn with a complete answer and no change, so
/// the person had to ask again. The same answer ended the turn after the split check.
/// </summary>
public partial class ProcessUserChatCommandHandlerTests
{
    private static AiResponse FailedSplit(Habit[] children) =>
        ChangeList(null, true, DeleteChange("delete", children[4..]), RenameChange("rename", [OneCharacterOff(children[0].Id)]));

    private static AiResponse AnswerToContinue() => new()
    {
        TextMessage = """{"aiMessage":"Your change is ready.","kind":"answer"}""",
        ConversationContext = new()
    };

    [Theory]
    [InlineData("en")]
    [InlineData("pt-BR")]
    public async Task ChangeListFailedRepair_AnAnswerAfterAFailedListGetsOneMoreRound(string language)
    {
        var run = await RunChangeListAsync(language, FailedSplit,
            children => [AnswerToContinue(), Split(children[4..], children[..4]), Text(language)]);

        run.ToolResults[0].Should().OnlyContain(result => result.Error == ChangeListCompiler.NotPrepared);
        run.Result.Value.AiMessage.Should().NotBe(NotPreparedFor(language));
        ShouldHoldTheWholeSplit(run);
    }

    [Fact]
    public async Task ChangeListFailedRepair_AnAnswerAfterTheSplitCheckGetsOneMoreRound()
    {
        var run = await RunChangeListAsync("en", children => Split(children[4..], []),
            children => [AnswerToContinue(), Split(children[4..], children[..4]), Text("en")]);

        ShouldHoldTheWholeSplit(run);
    }

    /// <summary>
    /// A list that holds nothing logs its request id and the change, the argument and the code of each error, and no
    /// record id or title. On staging a failed list left no trace of its errors in the log (thomasluizon/orbit-tickets#2782).
    /// </summary>
    [Fact]
    public async Task ChangeListFailedRepair_AListThatHoldsNothingLogsItsErrorCodes()
    {
        _logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var run = await RunChangeListAsync("en", FailedSplit, _ => [AnswerToContinue(), AnswerToContinue()]);

        var logged = LoggedState(ChangeListNotPreparedEventId).Should().ContainSingle().Subject;
        logged["Iteration"].Should().Be(1);
        logged["Errors"].Should().Be("rename::unknown_reference:bulk_update_habits:habit");
        logged["Errors"]!.ToString().Should().NotContain(run.Children[0].Id.ToString()[9..]).And.NotContain("Water");
    }

    private const int ChangeListNotPreparedEventId = 33;

    [Fact]
    public async Task ChangeListFailedRepair_TheExtraRoundRunsOnce()
    {
        var run = await RunChangeListAsync("en", FailedSplit, _ => [AnswerToContinue(), AnswerToContinue(), AnswerToContinue()]);

        run.ToolResults.Should().HaveCount(2, "the results of the failed list and the one corrective round");
        run.Result.Value.AiMessage.Should().Be(NotPreparedFor("en"));
        (await run.Store.GetAwaitingAsync(UserId)).Should().BeEmpty();
    }
}
