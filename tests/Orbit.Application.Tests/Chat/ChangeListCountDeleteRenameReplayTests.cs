using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Domain.Entities;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>
/// The failed attempts of the must-pass run on api 2ba40c9d6 (thomasluizon/orbit-tickets#3045). Each test replays the order of the
/// model calls of one failed attempt on the real request path.
/// </summary>
public partial class ProcessUserChatCommandHandlerTests
{
    private static AiToolCall CompleteWrite(string kind, string id, object arguments, bool complete = true)
    {
        var node = JsonSerializer.SerializeToNode(arguments)!.AsObject();
        node[TerminalWriteDirective.CompleteArgument] = complete;
        return new AiToolCall(kind, id, JsonSerializer.SerializeToElement(node));
    }

    private static AiToolCall QueryRead() => new("query_habits", "read", JsonSerializer.SerializeToElement(new { search = "Water" }));

    /// <summary>
    /// Attempts read-seven-day-count-en-1-r3 and -en-2-r1: the API refused the log with count_asked, the read then succeeded, and the answer
    /// was the question about a change. The refusal means that the message asks a question, so the turn owes no change.
    /// </summary>
    [Theory]
    [InlineData("en", "how many times did I do Water this week?")]
    [InlineData("pt-BR", "Conta quantas vezes completei Beber água nos últimos sete dias")]
    public async Task CountAsked_ASuccessfulReadAfterTheRefusedLogIsNotAnswerWithAQuestionAboutAChange(string language, string message)
    {
        Habit[] habits = language == "en" ? [CreateHabit("Water"), CreateHabit("Walk")] : [CreateHabit("Beber água"), CreateHabit("Caminhada")];
        var log = CompleteWrite("bulk_log_habits", "record", new { filter = new { search = habits[0].Title } }, complete: false);
        var failedTurns = Substitute.For<IFailedTurnRecorder>();
        _failedTurns = failedTurns;

        var run = await ReplayTurnAsync(message, language, habits, [[log], [QueryRead()]]);

        ListErrors(run).Select(error => error.Code).Should().Equal("count_asked");
        run.Held.Should().BeEmpty();
        run.Result.Value.AiMessage.Should().NotContain("Which habit should I change").And.NotContain("Qual hábito devo alterar");
        run.Result.Value.AiMessage.Should().NotContain("nothing is waiting");
        await failedTurns.DidNotReceive().RecordAsync(Arg.Any<FailedTurn>());
    }

    /// <summary>The count question still gets its write when the message also asks to record a completion.</summary>
    [Fact]
    public async Task CountAsked_TheLogSentAgainAfterTheRefusalIsHeld()
    {
        Habit[] habits = [CreateHabit("Water"), CreateHabit("Walk")];
        var log = CompleteWrite("bulk_log_habits", "record", new { filter = new { search = "Water" } });

        var run = await ReplayTurnAsync("how many times did I do Water this week? and mark it for today", "en", habits, [[log], [log]]);

        ListErrors(run).Select(error => error.Code).Should().Equal("count_asked");
        run.Held.Select(request => request.OperationId).Should().Equal("bulk_log_habits");
    }

    /// <summary>
    /// Attempt human-delete-both-pt-BR-1-r1, "apaga agua e caminhada": a list that declares itself complete held a search for one
    /// of the two habits that the message names, and the preview deleted one habit.
    /// </summary>
    [Fact]
    public async Task NamedHabits_ACompleteDeleteThatLeavesOutAHabitTheMessageNamesIsRefusedOnce()
    {
        Habit[] habits = [CreateHabit("Beber água"), CreateHabit("Caminhada"), CreateHabit("Ler")];
        var search = CompleteWrite("bulk_delete_habits", "delete", new { filter = new { search = "água" } });
        var both = CompleteWrite("bulk_delete_habits", "delete", new { habit_ids = habits[..2].Select(habit => habit.Id.ToString()) });

        var run = await ReplayTurnAsync("apaga agua e caminhada", "pt-BR", habits, [[search], [both]]);

        var refusal = ListErrors(run).Should().ContainSingle().Subject;
        refusal.Code.Should().Be("records_missing");
        refusal.Records.Should().ContainSingle().Which.Id.Should().Be(habits[1].Id.ToString());
        run.Held.Select(request => request.OperationId).Should().Equal("bulk_delete_habits");
        HeldRecordIds(run).Should().BeEquivalentTo(habits[..2].Select(habit => habit.Id.ToString()));
    }

    [Theory]
    [InlineData(false, "apaga agua e caminhada", false)]
    [InlineData(true, "apaga agua", false)]
    [InlineData(true, "apaga agua e ler", true)]
    public async Task NamedHabits_ADeleteThatHoldsEachNamedHabitOrIsNotCompleteIsNotRefused(bool complete, string message, bool refused)
    {
        Habit[] habits = [CreateHabit("Beber água"), CreateHabit("Caminhada"), CreateHabit("Ler")];
        var search = CompleteWrite("bulk_delete_habits", "delete", new { habit_ids = new[] { habits[0].Id.ToString() } }, complete);

        var run = await ReplayTurnAsync(message, "pt-BR", habits, [[search]]);

        ListErrors(run).Select(error => error.Code).Should().Equal(refused ? ["records_missing"] : Array.Empty<string>());
    }

    [Fact]
    public async Task NamedHabits_AnotherChangeOfTheListThatHoldsTheOtherNamedHabitIsNotRefused()
    {
        Habit[] habits = [CreateHabit("Beber água"), CreateHabit("Caminhada"), CreateHabit("Ler")];
        var delete = CompleteWrite("bulk_delete_habits", "delete", new { habit_ids = new[] { habits[0].Id.ToString() } });
        var rename = CompleteWrite("bulk_update_habits", "rename", new
        {
            filter = new { habit_ids = new[] { habits[1].Id.ToString() } },
            updates = new { title = "Corrida" }
        });

        var run = await ReplayTurnAsync("apaga agua e muda caminhada pra Corrida", "pt-BR", habits, [[delete, rename]]);

        ListErrors(run).Should().BeEmpty();
        run.Held.Select(request => request.OperationId).Should().BeEquivalentTo("bulk_delete_habits", "bulk_update_habits");
    }

    [Theory]
    [InlineData("apaga agua e caminhada", new[] { "Beber água", "Caminhada" }, new[] { "Beber água", "Caminhada" })]
    [InlineData("delete water and walk", new[] { "Water", "Walk", "Read" }, new[] { "Water", "Walk" })]
    [InlineData("delete water", new[] { "Water", "Water - 710ml" }, new string[0])]
    [InlineData("delete water", new[] { "Water", "Water" }, new string[0])]
    [InlineData("delete walk", new[] { "Walk", "Walk the dog" }, new string[0])]
    [InlineData("done, mark it", new[] { "Water", "Walk" }, new string[0])]
    public void NamedEachApart_NamesAHabitOnlyByAWordThatNoOtherTitleHolds(string message, string[] titles, string[] named) =>
        NamedHabitWords.NamedEachApart(message, [.. titles.Select(title => CreateHabit(title))]).Select(habit => habit.Title).Should().BeEquivalentTo(named);

    /// <summary>
    /// Attempt human-update-title-en-3-r2: the message gives the new name, and the model asked for it with a question that offers it.
    /// </summary>
    [Theory]
    [InlineData("en", "walk is now run.. change the name", "Run")]
    [InlineData("pt-BR", "caminhada agora é corrida.. muda o nome", "Corrida")]
    public async Task StatedName_AQuestionThatOffersTheNewNameOfTheMessageIsRefusedOnce(string language, string message, string name)
    {
        Habit[] habits = language == "en" ? [CreateHabit("Water"), CreateHabit("Walk")] : [CreateHabit("Beber água"), CreateHabit("Caminhada")];
        var ask = PlainAsk(NameCard(name));
        var update = CompleteWrite("bulk_update_habits", "update", new { filter = new { habit_ids = new[] { habits[1].Id.ToString() } }, updates = new { title = name } });

        var run = await ReplayTurnAsync(message, language, habits, [[ask], [update]]);

        var payload = RefusalOf(run, "value_already_stated");
        payload.Should().Contain(habits[1].Id.ToString()).And.NotContain(habits[0].Id.ToString());
        run.Issued.Should().BeEmpty();
        HeldRecordIds(run).Should().Equal(habits[1].Id.ToString());
    }

    [Theory]
    [InlineData("rename walk", "Run")]
    [InlineData("walk is now run", "Run")]
    [InlineData("rename walk to run", "Walk")]
    public async Task StatedName_AQuestionWhoseLabelsAreNotInTheMessageIsIssued(string message, string name)
    {
        Habit[] habits = [CreateHabit("Water"), CreateHabit("Walk")];

        var run = await ReplayTurnAsync(message, "en", habits, [[PlainAsk(NameCard(name))]]);

        run.ToolResults.SelectMany(round => round).Should().NotContain(result => result.Error == "value_already_stated");
        run.Issued.Should().ContainSingle();
    }

    private static List<ChatHistoryMessage> WaterConfirmationExchange() =>
    [
        .. WaterExchange(false),
        new(ChatHistoryMessage.UserRole, TypedAnswerEn),
        new(ChatHistoryMessage.AssistantRole, "Do you want to delete the last 2?")
    ];

    /// <summary>
    /// Attempt owner-water-confirmation-en-1-r3: the model declared a create for the new name beside the delete and the rename, no list of
    /// the turn held a create, and each list was refused for the missing create until a question ended the turn. The rename that gives the
    /// habits the new name that the person wrote is the change that the declared create stands for.
    /// </summary>
    [Fact]
    public async Task OwnerWater_ADeclaredCreateForTheNewNameIsMetByTheRenameOfTheKeptHabits()
    {
        var run = await RunChangeListAsync("en", children => WaterDelete(children, true, "delete", "edit", "create"),
            children => [DeleteAndRename(children, "delete", "edit", "create"), Text("en")],
            history: WaterConfirmationExchange(), message: "Yes, last 2");

        CodesOf(run.ToolResults[0]).Should().Equal(ChangeListCompiler.ActionMissing);
        run.ToolResults.Should().HaveCount(1, "the list that gives the new name to the kept habits is held at once");
        ShouldHoldTheWholeSplit(run);
    }

    [Fact]
    public async Task OwnerWater_ADeclaredCreateStaysMissingWhenTheRenameGivesNoNewNameOfTheMessage()
    {
        var run = await RunChangeListAsync("en", children => WaterDelete(children, true, "delete", "create"),
            children => [DeleteAndRename(children, "delete", "edit", "create"), DeleteAndRename(children, "delete", "edit", "create"), Text("en")],
            history: [new(ChatHistoryMessage.UserRole, "delete 2 of my Water - 710ml habits and rename the others, then add a new habit read")],
            message: "go on");

        run.ToolResults.SelectMany(CodesOf).Distinct().Should().Equal(ChangeListCompiler.ActionMissing);
        run.Result.Value.PendingOperations.Should().BeNullOrEmpty();
    }

    private static AiResponse DeleteAndRename(Habit[] children, params string[] actions) => ChangeList(null, true,
        ("delete", "bulk_delete_habits", new
        {
            request_actions = actions,
            habit_ids = children[4..].Select(child => child.Id.ToString()),
            delete_counts = OwnCount(children[4..])
        }),
        ("rename", "bulk_update_habits", new
        {
            request_actions = actions,
            filter = new { habit_ids = children[..4].Select(child => child.Id.ToString()) },
            updates = new { title = RenameTitle }
        }));

    private static string NameCard(string name) => $$"""
        {"form":"question","missing_input":"preference","questions":[{"type":"singleChoice","id":"new_name","prompt":"What should I rename it to?",
        "options":[{"id":"suggested","label":"{{name}}","recommended":true},{"id":"other","label":"Another name"}],"allowFreeText":true}]}
        """;
}
