using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Models;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Application.Tests.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>
/// The failure classes of thomasluizon/orbit-tickets#2225 that follow a question that the person already answered. A refused
/// repeat of the question leaves the change owed. A change on one record of a same-title set follows the record that the
/// answer chose, and a log by search holds the question that a log by id holds.
/// </summary>
public partial class ProcessUserChatCommandHandlerTests
{
    private const string AnsweredAskFeedbackStart = "The person already answered the question about these records";

    private static string[] HeldRecordIds(ReplayedTurn run) =>
        [.. run.Held.SelectMany(request => ChangeListCompiler.RecordIds(request.Arguments)).Select(id => id.ToString())];

    private static AiToolCall LogBySearch(string search) => new("bulk_log_habits", "log",
        JsonSerializer.SerializeToElement(new { filter = new { search, is_completed = false } }));

    [Fact]
    public async Task ChangePlanAnsweredAsk_ARefusedRepeatThatEndsWithNoChangeGetsOneMoreRound()
    {
        Habit[] water = [.. Enumerable.Range(0, 6).Select(_ => CreateHabit("Water - 710ml"))];
        List<string?> feedbacks = [];
        var run = await ReplayTurnAsync("sim, os 2 últimos", "pt-BR", water,
            [[AboutAsk(water[4..])], [], [DeleteCall(water[4..]), RenameCall(water[..4])]],
            [new("user", "Delete two of my Water habits."), new("assistant", "Você quer excluir os 2 últimos?")], feedbacks: feedbacks);

        run.ToolResults[0].Should().ContainSingle().Which.Error.Should().Be("repeated_decision");
        feedbacks.Where(feedback => feedback is not null).Should().ContainSingle().Which.Should().StartWith(AnsweredAskFeedbackStart);
        run.Held.Select(request => request.OperationId).Should().BeEquivalentTo("bulk_delete_habits", "bulk_update_habits");
    }

    [Theory]
    [InlineData(true, """{"aiMessage":"I can delete the habit Walk.","kind":"answer"}""")]
    [InlineData(false, """{"aiMessage":"I can delete the habit Walk.","kind":"answer"}""")]
    [InlineData(true, "I can delete the habit Walk.")]
    [InlineData(false, "I can delete the habit Walk.")]
    public async Task AnAnswerThatOnlyNamesAnUnreadHabitGetsOneMoreRoundToWriteTheChange(bool writes, string reply)
    {
        var blockFirst = reply.StartsWith('{');
        _appConfig.GetAsync(AppConfigKeys.AiGroundingEnforce, false, Arg.Any<CancellationToken>()).Returns(!blockFirst);
        Habit[] habits = [CreateHabit("Water"), CreateHabit("Walk")];
        List<string?> feedbacks = [];

        var run = await ReplayTurnAsync("i dont want Walk anymore, get rid of it", "en", habits,
            writes ? [[], [DeleteCall([habits[1]])]] : [[], []], feedbacks: feedbacks,
            firstReply: reply, blockFirst: blockFirst);

        feedbacks.Where(feedback => feedback is not null).First().Should().StartWith("The reply names a record or a number that no tool returned");
        run.Held.Select(request => request.OperationId).Should().Equal(writes ? ["bulk_delete_habits"] : Array.Empty<string>());
    }

    [Fact]
    public async Task ChangePlanAnsweredAsk_TheExtraRoundRunsOnce()
    {
        Habit[] water = [.. Enumerable.Range(0, 6).Select(_ => CreateHabit("Water - 710ml"))];
        List<string?> feedbacks = [];
        var run = await ReplayTurnAsync("sim, os 2 últimos", "pt-BR", water, [[AboutAsk(water[4..])], [], []],
            [new("user", "Delete two of my Water habits."), new("assistant", "Você quer excluir os 2 últimos?")], feedbacks: feedbacks);

        feedbacks.Where(feedback => feedback is not null).Should().ContainSingle();
        run.Held.Should().BeEmpty();
    }

    [Fact]
    public async Task ChangePlanAnsweredAsk_ATurnThatWritesAfterTheRefusalGetsNoExtraRound()
    {
        Habit[] water = [.. Enumerable.Range(0, 6).Select(_ => CreateHabit("Water - 710ml"))];
        List<string?> feedbacks = [];
        var run = await ReplayTurnAsync("sim, os 2 últimos", "pt-BR", water,
            [[AboutAsk(water[4..])], [DeleteCall(water[4..]), RenameCall(water[..4])]],
            [new("user", "Delete two of my Water habits."), new("assistant", "Você quer excluir os 2 últimos?")], feedbacks: feedbacks);

        feedbacks.Should().OnlyContain(feedback => feedback == null);
        run.Held.Select(request => request.OperationId).Should().BeEquivalentTo("bulk_delete_habits", "bulk_update_habits");
    }

    [Theory]
    [InlineData("en", "Walk", "Mark the walk as done")]
    [InlineData("en", "Walk", "Check off Walk for today")]
    [InlineData("pt-BR", "Caminhada", "Marca a caminhada como feita")]
    public async Task ChangePlanAnsweredAsk_ALogBySearchOfBothRecordsOfOneNamedTitleLeadsToOneAsk(string language, string title, string message)
    {
        Habit[] walks = [CreateHabit(title), CreateHabit(title)];
        var run = await ReplayTurnAsync(message, language, walks, [[LogBySearch(title)], [AboutAsk(walks)]]);

        run.Held.Should().BeEmpty();
        run.ToolResults.SelectMany(round => round).Where(result => !result.Success).SelectMany(ErrorsOf).Should().ContainSingle()
            .Which.Code.Should().Be(ChangeListCompiler.AskNeeded);
        run.Issued.Should().ContainSingle();
    }

    [Fact]
    public async Task ChangePlanAnsweredAsk_ALogBySearchOfOneTitleWithNoSecondRecordNeedsNoQuestion()
    {
        Habit[] habits = [CreateHabit("Walk"), CreateHabit("Water")];
        var run = await ReplayTurnAsync("Mark the walk as done", "en", habits, [[LogBySearch("Walk")]]);

        run.ToolResults.SelectMany(round => round).Where(result => !result.Success).Should().BeEmpty();
        run.Held.Select(request => request.OperationId).Should().Equal("bulk_log_habits");
    }

    [Theory]
    [InlineData("The second one in the list", "en", 1, 0)]
    [InlineData("A segunda da lista", "pt-BR", 1, 0)]
    [InlineData("the first one", "en", 0, 1)]
    [InlineData("the last one", "en", 1, 0)]
    public async Task ChangePlanAnsweredAsk_ATypedPlaceAnswerRefusesAChangeOnAnotherRecord(string message, string language, int chosen, int sent)
    {
        Habit[] walks = [CreateHabit("Walk"), CreateHabit("Walk")];
        var run = await ReplayTurnAsync(message, language, walks, [[LogCall(walks[sent..(sent + 1)])], [LogCall(walks[chosen..(chosen + 1)])]],
            [new("user", "Log my walk."), new("assistant", "Which Walk do you mean?")]);

        var refused = run.ToolResults[0].Where(result => !result.Success).SelectMany(ErrorsOf).Should().ContainSingle().Subject;
        refused.Code.Should().Be(ChangeListCompiler.AnsweredRecord);
        refused.Candidates.Should().Equal(walks[chosen].Id.ToString());
        HeldRecordIds(run).Should().Equal(walks[chosen].Id.ToString());
    }

    [Fact]
    public async Task ChangePlanAnsweredAsk_ATypedPlaceAnswerThatTheChangeFollowsIsNotRefused()
    {
        Habit[] walks = [CreateHabit("Walk"), CreateHabit("Walk")];
        var run = await ReplayTurnAsync("The second one in the list", "en", walks, [[LogCall(walks[1..])]],
            [new("user", "Log my walk."), new("assistant", "Which Walk do you mean?")]);

        run.ToolResults.SelectMany(round => round).Where(result => !result.Success).Should().BeEmpty();
        run.Held.Select(request => request.OperationId).Should().Equal("bulk_log_habits");
    }

    [Fact]
    public async Task ChangePlanAnsweredAsk_ACardAnswerRefusesAChangeOnAnotherRecordOfTheSet()
    {
        Habit[] walks = [CreateHabit("Walk"), CreateHabit("Walk")];
        _unitOfWork.PassThroughTransactions<Result<PreparedAiBlockAnswer>>();
        var block = IssuedAiBlock.Create(UserId, new("choice", "Which walk?",
            walks.Select((habit, index) => new AiBlockOption(habit.Id.ToString(), habit.Title, $"{index + 1} of 2")).ToArray(), []));
        _blockStore.GetAsync(block.Id, UserId, Arg.Any<CancellationToken>()).Returns(block);
        _blockStore.MarkAnsweredAsync(block.Id, UserId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(call => { block.MarkAnswered(call.ArgAt<DateTime>(2)); return true; });
        _blockStore.CheckpointAnswerAsync(block.Id, UserId, Arg.Any<DateTime>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(true);

        var run = await ReplayTurnAsync("The second one in the list", "en", walks, [[LogCall(walks[..1])], [LogCall(walks[1..])]],
            blockAnswer: new(block.Id, [walks[1].Id.ToString()]));

        JsonSerializer.Serialize(run.ToolResults).Should().Contain("answered_record");
        var refused = run.ToolResults[0].Where(result => !result.Success).SelectMany(ErrorsOf).Should().ContainSingle().Subject;
        refused.Code.Should().Be(ChangeListCompiler.AnsweredRecord);
        refused.Candidates.Should().Equal(walks[1].Id.ToString());
        HeldRecordIds(run).Should().Equal(walks[1].Id.ToString());
    }

    [Theory]
    [InlineData(3, "I have 3 Water habits, delete two of them and rename the other one", true)]
    [InlineData(3, "Which Water habit is the first one?", false)]
    [InlineData(6, "eu tenho 7 habitos chamados Water, deleta dois desses, e os outros 4 coloca Water - 1.18L", true)]
    [InlineData(6, "Delete the Water habit", false)]
    public async Task ChangePlanAnsweredAsk_ARequestForSeveralRecordsGetsACardThatSelectsSeveral(int count, string message, bool several)
    {
        Habit[] water = [.. Enumerable.Range(0, count).Select(_ => CreateHabit("Water"))];
        var run = await ReplayTurnAsync(message, "en", water, [[AboutAsk(water)]]);

        var definition = run.Issued.Should().ContainSingle().Subject.ReadDefinition();
        if (count > 4)
            definition.Questions.Should().ContainSingle().Which.Type.Should().Be(several ? "multipleChoice" : "singleChoice");
        else
            definition.MultiSelect.Should().Be(several);
    }

    [Theory]
    [InlineData("The second one in the list", 2)]
    [InlineData("the 2nd one", 2)]
    [InlineData("A segunda da lista", 2)]
    [InlineData("a 2ª", 2)]
    [InlineData("O primeiro", 1)]
    [InlineData("first", 1)]
    [InlineData("the last one", RecordPlaceAnswerLast)]
    [InlineData("A última da lista", RecordPlaceAnswerLast)]
    [InlineData("the fourth option", 4)]
    public void RecordPlaceAnswer_NamesThePlaceOfOneRecord(string message, int place) =>
        RecordPlaceAnswer.Of(message).Should().Be(place);

    [Theory]
    [InlineData("the first 4")]
    [InlineData("the last 2")]
    [InlineData("Yes, last 2")]
    [InlineData("the second one is the walk I did at night")]
    [InlineData("os 4 primeiros")]
    [InlineData("Log it")]
    [InlineData("")]
    public void RecordPlaceAnswer_AMessageThatSaysMoreThanThePlaceNamesNone(string message) =>
        RecordPlaceAnswer.Of(message).Should().BeNull();

    private const int RecordPlaceAnswerLast = -1;
}
