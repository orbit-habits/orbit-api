using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Models;
using Orbit.Application.Common;
using Orbit.Application.Tests.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>
/// The failed owner-water attempt of thomasluizon/orbit-tickets#2845: three lists of one delete each, all refused, ended
/// the turn with no preview and no question.
/// </summary>
public partial class ProcessUserChatCommandHandlerTests
{
    private static AiResponse EmptyWaterDelete() => ChangeList(null, true,
        ("delete", "bulk_delete_habits", new { request_actions = new[] { "delete", "edit" }, habit_ids = (string[]?)null, filter = (object?)null }));

    private Task<ChangeListRun> RunRefusedThreeTimesAsync(Func<Habit[], AiResponse> call, string language = "en",
        string[]? partKinds = null, List<ChatHistoryMessage>? history = null, string? message = null) =>
        RunChangeListAsync(language, call, children => [call(children), call(children), Text(language)],
            partKinds: partKinds, history: history, message: message);

    [Fact]
    public async Task EmptySelection_ADeleteWithNoIdsAndNoFilterGetsItsOwnRefusal()
    {
        var run = await RunRefusedThreeTimesAsync(_ => EmptyWaterDelete());

        var errors = run.ToolResults[0].SelectMany(ErrorsOf).ToArray();
        errors.Select(error => error.Code).Should().Equal(ChangeListCompiler.NoRecordSelected, ChangeListCompiler.ActionMissing);
        errors[0].Should().Match<ChangeError>(error => error.Change == "delete" && error.Path == "habit_ids"
            && error.Message.Contains("habit_ids or filter"));
    }

    [Theory]
    [InlineData("bulk_delete_habits", """{"habit_ids":[],"filter":null}""", true)]
    [InlineData("bulk_delete_habits", """{"filter":{"search":"","habit_ids":[],"all":null}}""", true)]
    [InlineData("bulk_delete_habits", """{"filter":{"all":true}}""", false)]
    [InlineData("bulk_update_habits", """{"filter":null,"items":null,"updates":{"title":"A"}}""", true)]
    [InlineData("bulk_update_habits", """{"items":[{"habit_id":"a","updates":{"title":"A"}}]}""", false)]
    [InlineData("update_habit", """{"habit_id":"","title":"A"}""", true)]
    [InlineData("update_goal", """{"goal_id":null,"title":"A"}""", true)]
    [InlineData("delete_goal", """{"goal_id":"a"}""", false)]
    [InlineData("bulk_update_habit_emojis", """{"filter":null}""", false)]
    public void EmptySelection_OnlyACallThatNamesNoRecordIsRefused(string kind, string arguments, bool refused)
    {
        var change = new ProposedChange("change", kind, JsonDocument.Parse(arguments).RootElement);

        ChangeListCompiler.SelectionError(change)?.Code.Should().Be(ChangeListCompiler.NoRecordSelected);
        (ChangeListCompiler.SelectionError(change) is not null).Should().Be(refused);
    }

    [Theory]
    [InlineData("en", "Which “Water - 710ml” habits should I delete?")]
    [InlineData("pt-BR", "Quais hábitos “Water - 710ml” devo excluir?")]
    public async Task EmptySelection_ATurnWhoseEveryListIsRefusedAsksWhichHabits(string language, string question)
    {
        var issued = CaptureIssuedBlocks();

        var run = await RunRefusedThreeTimesAsync(_ => EmptyWaterDelete(), language);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.Result.Value.AiMessage.Should().NotBe(NotPreparedFor(language));
        run.Result.Value.PendingOperations.Should().BeNullOrEmpty();
        (await run.Store.GetAwaitingAsync(UserId)).Should().BeEmpty();
        var definition = issued.Should().ContainSingle().Subject.ReadDefinition();
        var asked = definition.Questions.Should().ContainSingle().Subject;
        asked.Prompt.Should().Be(question);
        asked.Type.Should().Be("multipleChoice");
        asked.Options!.Select(option => option.Id).Should().Equal(run.Children.Select(child => child.Id.ToString()));
        ShouldAskWhichHabits(run);
    }

    /// <summary>The attempt itself: each delete prepared its records and only the rename was missing.</summary>
    [Fact]
    public async Task EmptySelection_ADeleteAloneRefusedUntilTheTurnEndsAsksWhichHabits()
    {
        var issued = CaptureIssuedBlocks();

        var run = await RunRefusedThreeTimesAsync(children => WaterDelete(children, true, "delete"));

        run.ToolResults.SelectMany(CodesOf).Distinct().Should().Equal(ChangeListCompiler.ActionMissing);
        issued.Should().ContainSingle();
        run.Result.Value.AiMessage.Should().NotBe(NotPreparedFor("en"));
        run.Result.Value.PendingOperations.Should().BeNullOrEmpty("half of the request is never held");
        run.Result.Value.Actions.Should().NotContain(action => action.Status == ActionStatus.Failed);
    }

    [Fact]
    public async Task EmptySelection_ARefusedRenameAsksWhichHabitsToChange()
    {
        var issued = CaptureIssuedBlocks();

        await RunRefusedThreeTimesAsync(_ => ChangeList(null, true,
            ("rename", "bulk_update_habits", new { updates = new { title = RenameTitle } })), message: "rename 2 of my Water - 710ml habits to Water - 1.18L");

        issued.Should().ContainSingle().Which.ReadDefinition().Questions![0].Prompt.Should().Be("Which “Water - 710ml” habits should I change?");
    }

    [Fact]
    public async Task EmptySelection_ARefusedLogAsksWhichHabitsThePersonMeans()
    {
        var issued = CaptureIssuedBlocks();

        await RunRefusedThreeTimesAsync(children => ChangeList(null, true,
            ("log", "bulk_log_habits", new { request_actions = new[] { "log", "delete" }, habit_ids = new[] { children[0].Id } })), message: "log 2 of my Water - 710ml habits");

        issued.Should().ContainSingle().Which.ReadDefinition().Questions![0].Prompt.Should().Be("Which “Water - 710ml” habits do you mean?");
    }

    /// <summary>
    /// No same-title set fits the request. The lists named no record, so the call of the model was refused and the server
    /// did not fail (thomasluizon/orbit-tickets#2933, #2943).
    /// </summary>
    [Theory]
    [InlineData("delete my walk and rename it", null)]
    [InlineData("delete my walk and rename it", null, "How many Water - 710ml habits do I have?")]
    public async Task EmptySelection_ATurnWithNoOpenSameTitleSetSaysTheCallWasRefusedNotThatTheServerFailed(string? message, string? asked,
        string? earlier = null)
    {
        var issued = CaptureIssuedBlocks();
        List<ChatHistoryMessage>? history = asked is not null
            ? [new(ChatHistoryMessage.UserRole, OwnerSplitMessageEn), new(ChatHistoryMessage.AssistantRole, asked)]
            : earlier is null ? null : [new(ChatHistoryMessage.UserRole, earlier)];

        var run = await RunRefusedThreeTimesAsync(_ => EmptyWaterDelete(), history: history, message: message);

        issued.Should().BeEmpty();
        run.Result.Value.AiMessage.Should().Be(RefusedSelectionFor("en")).And.NotBe(NotPreparedFor("en"));
    }

    /// <summary>
    /// A refused call of the model is no error of the server (thomasluizon/orbit-tickets#2877): when the last answer
    /// already asked about these habits and the lists are still refused, the same question is the answer.
    /// </summary>
    [Theory]
    [InlineData("en", "Which Water - 710ml habits should I delete?", "Which “Water - 710ml” habits should I delete?")]
    [InlineData("pt-BR", "Quais hábitos Water - 710ml devo excluir?", "Quais hábitos “Water - 710ml” devo excluir?")]
    public async Task EmptySelection_ATurnRefusedAfterThatAskedTheSameHabitsAsksAgain(string language, string asked, string question)
    {
        var issued = CaptureIssuedBlocks();
        List<ChatHistoryMessage> history =
            [new(ChatHistoryMessage.UserRole, OwnerSplitMessageEn), new(ChatHistoryMessage.AssistantRole, asked)];

        var run = await RunRefusedThreeTimesAsync(_ => EmptyWaterDelete(), language, history: history);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.Result.Value.AiMessage.Should().NotBe(NotPreparedFor(language));
        run.Result.Value.PendingOperations.Should().BeNullOrEmpty();
        issued.Should().ContainSingle().Which.ReadDefinition().Questions!.Should().ContainSingle().Which.Prompt.Should().Be(question);
        ShouldAskWhichHabits(run);
    }

    /// <summary>
    /// The recorded owner-water attempts of thomasluizon/orbit-tickets#2959: the person answered the question about the
    /// habits, the model sent one <c>bulk_delete_habits</c> with no ids and no filter, got the refusal and ended in text.
    /// The turn never ends in the plain "which habit" text: it asks one card that offers the six habits.
    /// </summary>
    [Theory]
    [InlineData("en", "Which “Water - 710ml” habits should I delete?", "the first 4")]
    [InlineData("pt-BR", "Quais hábitos “Water - 710ml” devo excluir?", "os 4 primeiros")]
    public async Task EmptySelection_AnEmptyDeleteAfterTheAnswerOfAnEarlierQuestionEndsInACardNotInPlainText(string language,
        string asked, string message)
    {
        var issued = CaptureIssuedBlocks();
        List<ChatHistoryMessage> history =
            [new(ChatHistoryMessage.UserRole, OwnerSplitMessageEn), new(ChatHistoryMessage.AssistantRole, asked)];

        var run = await RunChangeListAsync(language, _ => EmptyWaterDelete(), _ => [Text(language)], history: history, message: message);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.Result.Value.AiMessage.Should().NotBe(NotPreparedFor(language)).And.NotBe(AskWhichChangeFor(language));
        run.Result.Value.PendingOperations.Should().BeNullOrEmpty();
        var definition = issued.Should().ContainSingle().Subject.ReadDefinition();
        definition.Questions.Should().ContainSingle().Which.Options!.Select(option => option.Id)
            .Should().Equal(run.Children.Select(child => child.Id.ToString()));
        ShouldAskWhichHabits(run);
    }

    /// <summary>
    /// The acceptance case of thomasluizon/orbit-tickets#2959: the six "Water - 710ml" habits sit under two parents (four
    /// under Morning, two under Evening), so "the last 2" is the last two of all six, as the app lists them. The recorded
    /// delete holds no id and no filter. The server never picks the last two of one parent's group: the turn asks the card
    /// that offers all six, and nothing is held.
    /// </summary>
    [Theory]
    [InlineData("en", "Which 2 do you want to delete?", "the last 2")]
    [InlineData("en", "Which 2 do you want to delete?", "delete the last 2")]
    [InlineData("pt-BR", "Quais 2 você quer excluir?", "os 2 últimos")]
    public async Task EmptySelection_TheLastTwoOfSixHabitsUnderTwoParentsNeverDeletesTheLastTwoOfOneParent(string language,
        string asked, string message)
    {
        var issued = CaptureIssuedBlocks();
        List<ChatHistoryMessage> history =
            [new(ChatHistoryMessage.UserRole, "delete two of my Water - 710ml habits"), new(ChatHistoryMessage.AssistantRole, asked)];

        var run = await RunChangeListAsync(language, _ => EmptyWaterDelete(), _ => [Text(language)], history: history, message: message,
            arrange: (_, children) =>
            {
                var morning = CreateHabit("Morning");
                var evening = CreateHabit("Evening");
                foreach (var (child, index) in children.Select((child, index) => (child, index)))
                    child.SetParentHabitId(index < 4 ? morning.Id : evening.Id);
                SetupSelectionHabits([morning, evening, .. children]);
            });

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.Result.Value.AiMessage.Should().NotBe(NotPreparedFor(language)).And.NotBe(AskWhichChangeFor(language));
        var deleted = run.Result.Value.PendingOperations?.SelectMany(preview => preview.Items ?? [])
            .Where(item => item.Fields.Any(field => field.Field == "delete")).Select(item => item.EntityId).ToArray() ?? [];
        if (deleted.Length > 0)
            deleted.Should().BeEquivalentTo(run.Children[4..].Select(child => (Guid?)child.Id), "the last two of all six are the two under Evening");
        else
            issued.Should().ContainSingle().Subject.ReadDefinition().Questions.Should().ContainSingle();
    }

    /// <summary>
    /// The failed attempt that thomasluizon/orbit-tickets#2959 recorded last: after the answer of a question, the delete was
    /// refused for its missing action, then each list renamed by title, which takes in the two records that the delete holds,
    /// so the lists were refused for one record in two changes and the model ended in text. The person already answered, so
    /// the turn ends in the card of the six habits and never in "which habit should I change".
    /// </summary>
    [Theory]
    [InlineData("en", "Which 2 of the 6 habits do you want to delete?", "I answered that already, the first 4 stay and the last 2 go")]
    [InlineData("pt-BR", "Quais 2 dos 6 hábitos você quer excluir?", "isso eu já respondi, os 4 primeiros ficam e os 2 últimos saem")]
    public async Task EmptySelection_ListsRefusedForOneRecordInTwoChangesAfterAnAnswerEndInACardNotInPlainText(string language,
        string asked, string message)
    {
        var issued = CaptureIssuedBlocks();
        List<ChatHistoryMessage> history =
            [new(ChatHistoryMessage.UserRole, OwnerSplitMessageEn), new(ChatHistoryMessage.AssistantRole, asked)];
        (string, string, object) Delete(Habit[] children) => ("delete", "bulk_delete_habits",
            new { request_actions = new[] { "delete", "edit" }, habit_ids = children[4..].Select(child => child.Id.ToString()), delete_counts = OwnCount(children[4..]) });
        (string, string, object) RenameByTitle() => ("rename", "bulk_update_habits",
            new { request_actions = new[] { "delete", "edit" }, filter = new { search = "Water 710ml" }, updates = new { title = RenameTitle } });

        var run = await RunChangeListAsync(language, children => ChangeList(null, true, Delete(children)),
            children => [ChangeList(null, true, Delete(children), RenameByTitle()), ChangeList(null, true, Delete(children), RenameByTitle()), Text(language)],
            history: history, message: message);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.ToolResults.SelectMany(CodesOf).Should().Contain(ChangeListCompiler.RecordInTwoChanges);
        run.Result.Value.AiMessage.Should().NotBe(NotPreparedFor(language)).And.NotBe(AskWhichChangeFor(language));
        run.Result.Value.PendingOperations.Should().BeNullOrEmpty();
        issued.Should().ContainSingle().Subject.ReadDefinition().Questions.Should().ContainSingle().Which.Options!.Select(option => option.Id)
            .Should().Equal(run.Children.Select(child => child.Id.ToString()));
    }

    private static string AskWhichChangeFor(string language) => language == "en"
        ? "I could not prepare that change yet. Which habit should I change, and what should it become?"
        : "Ainda não consegui preparar essa alteração. Qual hábito devo alterar, e como ele deve ficar?";

    /// <summary>
    /// "Delete my walk and rename it": the model sends three empty delete lists and no same-title set matches
    /// (thomasluizon/orbit-tickets#2943). The turn asks which habits to change, says no server error, and holds nothing.
    /// </summary>
    [Theory]
    [InlineData("en", "delete my walk and rename it")]
    [InlineData("pt-BR", "apague minha caminhada e renomeie")]
    public async Task EmptySelection_ThreeEmptyDeletesForAWalkAskWhichHabitAndHoldNothing(string language, string message)
    {
        var run = await RunRefusedThreeTimesAsync(_ => EmptyWaterDelete(), language, message: message);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.ToolResults.SelectMany(CodesOf).Distinct().Should().Contain(ChangeListCompiler.NoRecordSelected);
        run.Result.Value.AiMessage.Should().Be(RefusedSelectionFor(language)).And.NotBe(NotPreparedFor(language));
        run.Result.Value.PendingOperations.Should().BeNullOrEmpty();
        run.Result.Value.Actions.Should().NotContain(action => action.Status == ActionStatus.Failed);
        (await run.Store.GetAwaitingAsync(UserId)).Should().BeEmpty();
    }

    [Fact]
    public async Task EmptySelection_AClientWithNoQuestionCardSaysTheCallWasRefusedNotThatTheServerFailed()
    {
        var issued = CaptureIssuedBlocks();

        var run = await RunRefusedThreeTimesAsync(_ => EmptyWaterDelete(), partKinds: ["habitList"]);

        issued.Should().BeEmpty();
        run.Result.Value.AiMessage.Should().Be(RefusedSelectionFor("en")).And.NotBe(NotPreparedFor("en"));
    }

    /// <summary>
    /// The answer of the card is no message that the person wrote: its JSON holds the old title, so it must not hide the
    /// new name that an earlier message gave.
    /// </summary>
    [Fact]
    public async Task EmptySelection_TheAnswerOfTheCardStillOwesTheRenameOfAnEarlierMessage()
    {
        _unitOfWork.PassThroughTransactions<Result<PreparedAiBlockAnswer>>();
        var block = (IssuedAiBlock?)null;
        AiBlockAnswer Answer(Habit[] children)
        {
            block = IssuedAiBlock.Create(UserId, new(AiBlockKinds.Question, string.Empty, [], [],
                Questions: [new AiQuestion("record", "multipleChoice", "Which “Water - 710ml” habits should I delete?",
                    [.. children.Select(child => new AiQuestionOption(child.Id.ToString(), child.Title))], false)]));
            _blockStore.GetAsync(block.Id, UserId, Arg.Any<CancellationToken>()).Returns(block);
            _blockStore.MarkAnsweredAsync(block.Id, UserId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
                .Returns(call => { block.MarkAnswered(call.ArgAt<DateTime>(2)); return true; });
            _blockStore.CheckpointAnswerAsync(block.Id, UserId, Arg.Any<DateTime>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(true);
            return new(block.Id, [], Answers: [new("record", [.. children[4..].Select(child => child.Id.ToString())])]);
        }

        var run = await RunChangeListAsync("en", children => WaterDelete(children, true, "delete"),
            children => [WaterRename(children, true, "edit"), Text("en")], message: "Answer", blockAnswer: Answer,
            history: [new(ChatHistoryMessage.UserRole, OwnerSplitMessageEn)]);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        CodesOf(run.ToolResults[0]).Should().Equal(ChangeListCompiler.ActionMissing);
        ShouldHoldTheWholeSplit(run);
    }

    /// <summary>A refused list that names no record is the call of the model that failed, so the answer is no server error (thomasluizon/orbit-tickets#2943).</summary>
    private static string RefusedSelectionFor(string language) => language == "en"
        ? "I couldn't tell which habits you mean, so nothing is waiting for your approval. Tell me which habits to change."
        : "Não consegui identificar quais hábitos você quer dizer, então nada ficou esperando a sua aprovação. Diga quais hábitos devo alterar.";

    [Fact]
    public async Task EmptySelection_ThePortugueseAnswerOfARefusedListIsNoServerError()
    {
        var run = await RunRefusedThreeTimesAsync(_ => EmptyWaterDelete(), "pt-BR", message: "delete my walk and rename it");

        run.Result.Value.AiMessage.Should().Be(RefusedSelectionFor("pt-BR")).And.NotBe(NotPreparedFor("pt-BR"));
    }

    private static void ShouldAskWhichHabits(ChangeListRun run) =>
        run.Result.Value.Parts.Should().ContainSingle(part => part is ChatBlockPart, "a refused same-title request ends in a question");

    private List<IssuedAiBlock> CaptureIssuedBlocks()
    {
        var issued = new List<IssuedAiBlock>();
        _blockStore.AddAsync(Arg.Do<IssuedAiBlock>(issued.Add), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        return issued;
    }
}
