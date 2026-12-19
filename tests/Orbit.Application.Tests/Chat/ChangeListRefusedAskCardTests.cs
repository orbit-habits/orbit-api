using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Domain.Entities;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>The refused asks that still ended a turn with no card and no preview (thomasluizon/orbit-tickets#2879).</summary>
public partial class ProcessUserChatCommandHandlerTests
{
    private static AiToolCall RecordsAsk(string question, params object[] about) => new("ask", "ask",
        JsonSerializer.SerializeToElement(new { form = "choice", missing_input = "record_selection", question, about }));

    private static string[] CardRecords(IssuedAiBlock block)
    {
        var card = block.ReadDefinition();
        return [.. card.Questions?.SelectMany(question => question.Options!).Select(option => option.Id)
            ?? card.Options.Select(option => option.Id)];
    }

    [Theory]
    [InlineData("en", "Delete two of my Water habits")]
    [InlineData("pt-BR", "Exclui dois dos meus hábitos Water")]
    public async Task RefusedAsk_AnUnknownRecordGetsTheCardOfTheSetThatTheMessageNames(string language, string message)
    {
        Habit[] water = [CreateHabit("Water"), CreateHabit("Water"), CreateHabit("Water")];

        var run = await ReplayTurnAsync(message, language, water,
            [[RecordsAsk("?", water[0].Id, Guid.NewGuid())]]);

        run.ToolResults.Should().ContainSingle().Which.Should().ContainSingle().Which.Error.Should().Be("unknown_record");
        CardRecords(run.Issued.Should().ContainSingle().Subject).Should().BeEquivalentTo(water.Select(habit => habit.Id.ToString()));
    }

    [Fact]
    public async Task RefusedAsk_AMessageThatNamesNoSetTakesTheSetOfTheRecordsOfTheAsk()
    {
        Habit[] water = [CreateHabit("Water - 710ml"), CreateHabit("Water - 710ml")];
        Habit[] walks = [CreateHabit("Walk"), CreateHabit("Walk")];

        var run = await ReplayTurnAsync("delete one of my bottle habits", "en", [.. water, .. walks],
            [[RecordsAsk("Which bottle?", water[0].Id)]]);

        var card = run.Issued.Should().ContainSingle().Subject;
        CardRecords(card).Should().BeEquivalentTo(water.Select(habit => habit.Id.ToString()));
        card.ReadDefinition().Title.Should().Be("Which bottle?");
    }

    [Theory]
    [InlineData("en", "delete some of my Walk and Water habits", "Which “Walk”, “Water” habits do you mean?")]
    [InlineData("pt-BR", "apaga alguns hábitos Walk e Water", "Quais hábitos “Walk”, “Water” você quer dizer?")]
    public async Task RefusedAsk_AMessageThatNamesTwoSetsGetsOneCardWithBoth(string language, string message, string question)
    {
        Habit[] habits = [CreateHabit("Walk"), CreateHabit("Walk"), CreateHabit("Water"), CreateHabit("Water")];

        var run = await ReplayTurnAsync(message, language, habits, [[RecordsAsk(string.Empty)]]);

        var card = run.Issued.Should().ContainSingle().Subject;
        card.ReadDefinition().Title.Should().Be(question);
        CardRecords(card).Should().BeEquivalentTo(habits.Select(habit => habit.Id.ToString()));
    }

    [Theory]
    [InlineData("pt-BR", "coloca isso no app pra mim", null, "preview_asks_approval",
        """{"form":"question","missing_input":"preference","questions":[{"id":"ok","type":"yesNo","prompt":"Quer que eu crie?"}]}""")]
    [InlineData("en", "create it for me", "image", "setup_before_change",
        """{"form":"choice","missing_input":"habit_setup","question":"Which title?","options":[{"id":"film","label":"Film"},{"id":"cinema","label":"Cinema"}]}""")]
    [InlineData("en", "delete all my habits", null, "items_already_named",
        """{"form":"choice","missing_input":"bulk_selection","question":"Which ones?","options":[{"id":"a","label":"Read"},{"id":"b","label":"Run"}]}""")]
    public async Task RefusedAsk_AValidCardThatTheModelDidNotReplaceWithAChangeIsShown(string language, string message,
        string? image, string code, string arguments)
    {
        var run = await ReplayTurnAsync(message, language, [],
            [[new AiToolCall("ask", "ask", ParseArguments(arguments))], []], image: image is null ? null : [0x89, 0x50, 0x4E, 0x47]);

        run.ToolResults.Should().ContainSingle().Which.Should().ContainSingle().Which.Error.Should().Be(code);
        run.Issued.Should().ContainSingle();
    }

    [Fact]
    public async Task RefusedAsk_ABadRecordReferenceGetsTheCardOfTheSetThatTheMessageNames()
    {
        _shortReferences = true;
        Habit[] water = [CreateHabit("Water"), CreateHabit("Water")];
        var pickList = new AiToolCall("ask", "ask", ParseArguments(
            """{"form":"pickList","missing_input":"bulk_selection","title":"Which ones?","action":"log_habits","items":[{"id":"a","label":"Water","arguments":{"habit_id":"ffffffff"}}]}"""));

        var run = await ReplayTurnAsync("Log my Water habit", "en", water, [[pickList]], partKinds: ["choice", "question", "pickList"]);

        run.ToolResults.Should().ContainSingle().Which.Should().ContainSingle().Which.Error.Should().StartWith("unknown_reference");
        CardRecords(run.Issued.Should().ContainSingle().Subject).Should().BeEquivalentTo(water.Select(habit => habit.Id.ToString()));
    }

    [Fact]
    public async Task RefusedAsk_AFormThatTheClientCannotShowGetsTheRecordsCard()
    {
        Habit[] water = [CreateHabit("Water"), CreateHabit("Water")];
        var several = new AiToolCall("ask", "ask", ParseArguments(
            """{"form":"question","missing_input":"preference","questions":[{"id":"when","type":"multipleChoice","prompt":"Which times?","options":[{"id":"am","label":"Morning"},{"id":"pm","label":"Evening"}]}]}"""));

        var run = await ReplayTurnAsync("Delete one of my Water habits", "en", water, [[several]], partKinds: ["choice"]);

        run.ToolResults.Should().ContainSingle().Which.Should().ContainSingle().Which.Error.Should().Be("ask_form_unsupported");
        CardRecords(run.Issued.Should().ContainSingle().Subject).Should().BeEquivalentTo(water.Select(habit => habit.Id.ToString()));
    }

    [Theory]
    [InlineData("en")]
    [InlineData("pt-BR")]
    public async Task RefusedAsk_AHabitLimitRefusalKeepsTheCapacityAnswer(string language)
    {
        var yesNo = new AiToolCall("ask", "ask", ParseArguments(
            """{"form":"question","missing_input":"preference","questions":[{"id":"ok","type":"yesNo","prompt":"Create one more habit?"}]}"""));
        var refused = ChangeList(null, true, ("refused", RefusedTool, new { note = "one more habit" }));
        var issued = new List<IssuedAiBlock>();
        _blockStore.AddAsync(Arg.Do<IssuedAiBlock>(issued.Add), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);

        var run = await RunChangeListAsync(language,
            _ => new AiResponse { ConversationContext = new(), ToolCalls = [yesNo] },
            _ => [refused, Text(language)],
            arrange: (_, _) => RefuseWritesOf(language, "capacity"),
            message: "create one more habit for me",
            tools: [new RefusedChangeTool(), RealAskTool()]);

        run.ToolResults[0].Should().ContainSingle().Which.Error.Should().Be("preview_asks_approval");
        issued.Should().BeEmpty();
        run.Result.Value.AiMessage.Should().Be(LimitReasonFor(language) + " " + CapacityNextStepFor(language));
    }

    [Fact]
    public async Task RefusedAsk_AnAnsweredDecisionIsNotAskedAgain()
    {
        Habit[] water = [CreateHabit("Water"), CreateHabit("Water")];

        var run = await ReplayTurnAsync("the first one", "en", water, [[RecordsAsk("Which one?", water[0].Id, water[1].Id)]],
            [new("user", "Delete a Water habit."), new("assistant", "Do I delete the first or the last?")]);

        run.ToolResults[0].Should().ContainSingle().Which.Error.Should().Be("repeated_decision");
        run.Issued.Should().BeEmpty();
    }
}
