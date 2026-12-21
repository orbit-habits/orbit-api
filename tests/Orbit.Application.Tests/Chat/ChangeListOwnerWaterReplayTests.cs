using System.Text.Json;
using FluentAssertions;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Domain.Entities;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>
/// The owner-water cases of the must-pass run on api c8c94aa73 (thomasluizon/orbit-tickets#2782): the person asks to delete
/// some same-title habits and to rename the others, and the model sends the delete alone. Each test replays the order of
/// the calls of a failed attempt of that run.
/// </summary>
public partial class ProcessUserChatCommandHandlerTests
{
    private static AiResponse WaterDelete(Habit[] children, bool complete, params string[] actions) => ChangeList(null, complete,
        ("delete", "bulk_delete_habits", new { request_actions = actions, habit_ids = children[4..].Select(child => child.Id.ToString()), delete_counts = OwnCount(children[4..]) }));

    private static AiResponse WaterRename(Habit[] children, bool complete, params string[] actions) => ChangeList(null, complete,
        ("rename", "bulk_update_habits", new
        {
            request_actions = actions,
            filter = new { habit_ids = children[..4].Select(child => child.Id.ToString()) },
            updates = new { title = RenameTitle }
        }));

    private static List<ChatHistoryMessage> WaterExchange(bool portuguese) => portuguese
        ?
        [
            new(ChatHistoryMessage.UserRole, "eu tenho 7 habitos chamados Water - 710ml deleta dois desses, e os outros 4 coloca Water - 1.18L"),
            new(ChatHistoryMessage.AssistantRole, "Eu excluo os dois últimos ou os dois primeiros? Mantém quais?"),
            new(ChatHistoryMessage.UserRole, "4 primeiros"),
            new(ChatHistoryMessage.AssistantRole, "Quais 2 dos 6 hábitos você quer excluir?")
        ]
        :
        [
            new(ChatHistoryMessage.UserRole, "i have 7 habits called Water - 710ml delete two of them, and change the other 4 to Water - 1.18L"),
            new(ChatHistoryMessage.AssistantRole, "Do I delete the last two or the first two? Which ones do you keep?"),
            new(ChatHistoryMessage.UserRole, "first 4"),
            new(ChatHistoryMessage.AssistantRole, "Which 2 of the 6 habits do you want to delete?")
        ];

    private const string TypedAnswerEn = "i already answered that, i said keep the first 4, that means delete the last 2";
    private const string TypedAnswerPt = "ja respondi isos, eu falei pra manter os 4 primeiros, isso significa q é pra excluir os 2 ultimos";

    /// <summary>
    /// Attempt owner-water-request-en-2-r1: the model declared delete and edit, sent the delete alone, dropped the edit from
    /// its declaration, declared it again, dropped it again, and the delete alone got its preview. The rename came one round
    /// later as a second preview. A kind that a refused list named stays owed until a list holds it.
    /// </summary>
    [Fact]
    public async Task OwnerWater_ADeleteThatDropsTheNamedRenameFromItsDeclarationAfterARefusalHoldsNoPreview()
    {
        var run = await RunChangeListAsync("en", children => WaterDelete(children, true, "delete", "edit"),
            children => [WaterDelete(children, false, "delete"), WaterDelete(children, false, "delete", "edit"),
                WaterDelete(children, false, "delete"), WaterDelete(children, false, "delete"), WaterRename(children, false, "edit"), Text("en")]);

        run.ToolResults.Should().HaveCount(3, "the third refusal for the missing action ends the repair rounds");
        run.ToolResults.SelectMany(CodesOf).Distinct().Should().Equal(ChangeListCompiler.ActionMissing);
        run.Result.Value.PendingOperations.Should().BeNullOrEmpty("a delete without the rename that the request named is half of the request");
        ShouldAskWhichHabits(run);
        (await run.Store.GetAwaitingAsync(UserId)).Should().BeEmpty();
    }

    [Fact]
    public async Task OwnerWater_AReadBetweenTheRefusalAndTheNextDeleteKeepsTheRenameOwed()
    {
        var run = await RunChangeListAsync("en", children => WaterDelete(children, true, "delete", "edit"),
            children => [new() { ToolCalls = [new AiToolCall("query_habits", "read-1", JsonDocument.Parse("{}").RootElement)] },
                WaterDelete(children, false, "delete"), WaterDelete(children, false, "delete"), Text("en")],
            tools: new QueryHabitsTool(_habitRepo, _userRepo, _userDateService, _scheduleLogReader));

        run.ToolResults[1].Should().ContainSingle(result => result.Name == "query_habits" && result.Success);
        CodesOf(run.ToolResults[2]).Should().Equal([ChangeListCompiler.ActionMissing], "a read changes nothing that the request owes");
        run.Result.Value.PendingOperations.Should().BeNullOrEmpty();
        (await run.Store.GetAwaitingAsync(UserId)).Should().BeEmpty();
    }

    [Fact]
    public async Task OwnerWater_TheRenameAloneAfterARefusedDeleteThatDroppedItJoinsTheDelete()
    {
        var run = await RunChangeListAsync("en", children => WaterDelete(children, true, "delete", "edit"),
            children => [WaterDelete(children, false, "delete"), WaterRename(children, true, "edit"), Text("en")]);

        CodesOf(run.ToolResults[0]).Should().Equal(ChangeListCompiler.ActionMissing);
        ShouldHoldTheWholeSplit(run);
    }

    /// <summary>
    /// The model declares a create for the new name, sends the delete alone, and then sends the delete and the rename that the person
    /// asked for. The rename gives the new name, so the create of the first declaration is not missing.
    /// </summary>
    [Fact]
    public async Task OwnerWater_ARenameThatFollowsADeclaredCreateIsHeldWithTheDelete()
    {
        var run = await RunChangeListAsync("en", children => WaterDelete(children, true, "delete", "create"),
            children => [Split(children[4..], children[..4]), Text("en")], history: WaterExchange(false), message: TypedAnswerEn);

        CodesOf(run.ToolResults[0]).Should().Equal(ChangeListCompiler.ActionMissing);
        ShouldHoldTheWholeSplit(run);
    }

    /// <summary>
    /// Attempts of the run on api 4cb839f60 (thomasluizon/orbit-tickets#2834): the model sends the delete alone, declares
    /// no edit, and sends the same delete again. The request names a new title, so no list without the rename is held.
    /// </summary>
    [Theory]
    [InlineData("en")]
    [InlineData("pt-BR")]
    public async Task OwnerWater_ADeleteAloneSentTwiceForARequestThatNamesANewTitleOwesTheRename(string language)
    {
        var run = await RunChangeListAsync(language, children => WaterDelete(children, true, "delete"),
            children => [WaterDelete(children, true, "delete"), WaterRename(children, true, "edit"), Text(language)]);

        run.ToolResults.Should().HaveCount(2);
        run.ToolResults.SelectMany(CodesOf).Distinct().Should().Equal(ChangeListCompiler.ActionMissing);
        ShouldHoldTheWholeSplit(run);
    }

    /// <summary>
    /// Attempts owner-water-typed-answer-pt-BR-1-r1, -r2 and -pt-BR-3-r1: the last message only says which habits to delete,
    /// and the rename sits in the first message of the conversation. The check of a list that splits the habits quotes the
    /// messages of the person in order and leaves out the questions of the assistant.
    /// </summary>
    [Theory]
    [InlineData("en", "i have 7 habits called Water - 710ml delete two of them, and change the other 4 to Water - 1.18L", "first 4", TypedAnswerEn)]
    [InlineData("pt-BR", "eu tenho 7 habitos chamados Water - 710ml deleta dois desses, e os outros 4 coloca Water - 1.18L", "4 primeiros", TypedAnswerPt)]
    public async Task OwnerWater_TheSplitCheckQuotesEveryMessageOfThePersonInOrder(string language, string first, string second, string typed)
    {
        var run = await RunChangeListAsync(language, children => WaterRename(children, true, "edit"),
            children => [WaterRename(children, true, "edit"), Text(language)], history: WaterExchange(language == "pt-BR"), message: typed);

        var message = run.ToolResults.Should().ContainSingle().Subject.SelectMany(ErrorsOf).Distinct().Should().ContainSingle().Subject.Message;
        message.Should().Contain($"The person wrote, oldest first: \"{first}\" \"{second}\" \"{typed}\".");
        message.Should().NotContain("Which 2 of the 6").And.NotContain("Quais 2 dos 6");
    }

    /// <summary>
    /// Attempts owner-water-typed-answer-en-1-r1 and -en-2-r2: the model exchanged the counts, deleted 4 and renamed 2, and
    /// held that list after the check. The check names the places that the person keeps next to the words of the person.
    /// </summary>
    [Fact]
    public async Task OwnerWater_TheSplitCheckOfExchangedCountsQuotesTheKeptPlaces()
    {
        var run = await RunChangeListAsync("en", children => Split(children[..4], children[4..]),
            children => [Split(children[4..], children[..4]), Text("en")], history: WaterExchange(false), message: TypedAnswerEn);

        var message = run.ToolResults.Should().ContainSingle().Subject.SelectMany(ErrorsOf).Distinct().Should().ContainSingle().Subject.Message;
        message.Should().Contain("deletes 4 (places 1, 2, 3, 4), edits 2 (places 5, 6) and leaves unchanged 0")
            .And.Contain("keep the first 4").And.Contain("The places that the person keeps are never deleted.");
        ShouldHoldTheWholeSplit(run);
    }

    [Fact]
    public async Task OwnerWater_TheQuoteHoldsTheLastFourMessagesCutShortWithNoDoubleQuote()
    {
        var history = new List<ChatHistoryMessage>();
        for (var index = 1; index <= 5; index++)
            history.Add(new(ChatHistoryMessage.UserRole, $"message {index}"));
        history[4] = new(ChatHistoryMessage.UserRole, "say \"hi\"\n" + new string('x', 400));
        var run = await RunChangeListAsync("en", children => WaterRename(children, true, "edit"),
            children => [WaterRename(children, true, "edit"), Text("en")], history: history, message: "last message");

        var message = run.ToolResults.Should().ContainSingle().Subject.SelectMany(ErrorsOf).Distinct().Should().ContainSingle().Subject.Message;
        message.Should().Contain($"The person wrote, oldest first: \"message 3\" \"message 4\" \"{("say 'hi' " + new string('x', 400))[..240]}...\" \"last message\". ")
            .And.NotContain("message 1").And.NotContain("message 2");
    }
}
