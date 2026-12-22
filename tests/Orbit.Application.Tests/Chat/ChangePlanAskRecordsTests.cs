using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Models;
using Orbit.Application.Chat.References;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Application.Tests.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Services;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>
/// The id form of <c>about</c> on the <c>ai_change_plan</c> ask (thomasluizon/orbit-tickets#2611). The reads of the turn show
/// each habit by its short reference, so the model sends that reference in <c>about</c>. The chat boundary resolves it to the
/// full GUID that the record card reads, and the typed error names the form that arrived.
/// </summary>
public partial class ProcessUserChatCommandHandlerTests
{
    [Theory]
    [InlineData(8)]
    [InlineData(12)]
    public async Task ChangePlanAskRecords_ShortReferencesBuildTheCardOfTheirHabits(int length)
    {
        _shortReferences = true;
        var run = await RunAboutAskAsync(3, "en", ["choice", "question"],
            (children, _) => children.Select(child => child.Id.ToString("N")[..length]));

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        var definition = run.Issued.Should().ContainSingle().Subject.ReadDefinition();
        definition.Options.Select(option => option.Id).Should().BeEquivalentTo(run.Children.Select(child => child.Id.ToString()));
        run.ToolResults.Should().BeEmpty("a valid ask ends the reply");
    }

    [Fact]
    public async Task ChangePlanAskRecords_GuidsAndShortReferencesMixInOneCard()
    {
        _shortReferences = true;
        var run = await RunAboutAskAsync(3, "en", ["choice", "question"],
            (children, _) => [children[0], children[1].Id.ToString("N")[..8], children[2]]);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.Issued.Should().ContainSingle().Subject.ReadDefinition().Options.Select(option => option.Id)
            .Should().BeEquivalentTo(run.Children.Select(child => child.Id.ToString()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangePlanAskRecords_GuidsBuildTheCardWithShortReferencesOnOrOff(bool shortReferences)
    {
        _shortReferences = shortReferences;
        var run = await RunAboutAskAsync(3, "en", ["choice", "question"], (children, _) => children);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.Issued.Should().ContainSingle();
    }

    [Theory]
    [InlineData("reference")]
    [InlineData("guid")]
    [InlineData("text")]
    public async Task ChangePlanAskRecords_AnUnknownRecordIsTurnedDownWithTheFormThatArrived(string form)
    {
        _shortReferences = true;
        var run = await RunAboutAskAsync(3, "en", ["choice", "question"], (children, stranger) =>
        [
            children[0], children[1],
            form switch
            {
                "reference" => "0a1b2c3d",
                "guid" => stranger.Id,
                _ => "Water - 710ml"
            }
        ]);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        CardRecords(run.Issued.Should().ContainSingle().Subject).Should()
            .BeEquivalentTo(run.Children.Select(child => child.Id.ToString()), "the server card holds only the person's records");
        var failed = run.ToolResults.Should().ContainSingle().Which.Should().ContainSingle().Subject;
        failed.Error.Should().Be("unknown_record");
        JsonSerializer.Serialize(failed.Payload).Should().Be($$"""{"error":"unknown_record","count":1,"forms":["{{form}}"]}""");
        JsonSerializer.Serialize(failed).Should().NotContain(run.Stranger.Id.ToString());
    }

    [Fact]
    public async Task ChangePlanAskRecords_TheSameRefusedChangeSentAgainRuns()
    {
        var run = await RunShortRequestAsync("Delete the Water - 710ml habit.", "en", children => [DeleteCall(children[..1])],
            changePlan: true, resend: true);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.ToolResults.SelectMany(round => round).Where(result => !result.Success).SelectMany(ErrorsOf).Should().ContainSingle()
            .Which.Code.Should().Be(ChangeListCompiler.AskNeeded);
        run.Held.Select(request => request.OperationId).Should().Equal(["bulk_delete_habits"], "the second send runs");
    }

    [Fact]
    public async Task ChangePlanAskRecords_AnAnswerToTheLastQuestionNeedsNoQuestionAgain()
    {
        List<ChatHistoryMessage> history = [new("user", "Delete a Water habit."), new("assistant", "Which Water - 710ml do you mean?")];
        var run = await RunShortRequestAsync("The first one.", "en", children => [DeleteCall(children[..1], "Delete a Water habit")],
            changePlan: true, history: history);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.ToolResults.SelectMany(round => round).Where(result => !result.Success).Should().BeEmpty();
        run.Held.Select(request => request.OperationId).Should().Equal(["bulk_delete_habits"]);
    }

    [Fact]
    public async Task ChangePlanAskRecords_ACountOrAWholeSetNeedsNoQuestion()
    {
        var run = await RunShortRequestAsync("Delete the first two Water - 710ml habits.", "en", children => [DeleteCall(children[..2])],
            changePlan: true, resend: true);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.ToolResults.SelectMany(round => round).Where(result => !result.Success).SelectMany(ErrorsOf).Should().ContainSingle()
            .Which.Code.Should().Be(ChangeListCompiler.CheckSplit, "the split is checked once and nothing is asked");
        run.Result.Value.PendingOperations.Should().ContainSingle().Which.CapabilityId.Should().NotBeNull();
        run.Held.Select(request => request.OperationId).Should().Equal("bulk_delete_habits", "bulk_delete_habits");
    }

    [Fact]
    public async Task ChangePlanAskRecords_AFailedAskOfTheTurnIsNoReasonToRefuseTheWrite()
    {
        var ask = new AiToolCall("ask", "ask", ParseArguments(
            """{"missing_input":"record_selection","form":"choice","question":"Which?","options":[{"id":"a","label":"First"},{"id":"b","label":"Second"}]}"""));
        var run = await RunShortRequestAsync("Delete the Water - 710ml habit.", "en", children => [DeleteCall(children[..1])],
            firstRound: [ask], parts: false, changePlan: true);

        run.ToolResults.SelectMany(round => round).Where(result => result.Error == ChangeListCompiler.NotPrepared)
            .Should().BeEmpty("the failed ask used the question of the turn");
        run.Held.Select(request => request.OperationId).Should().Equal("bulk_delete_habits");
    }

    [Fact]
    public async Task ChangePlanAskRecords_AnUnrelatedQuestionInTheHistoryStillGetsAskNeeded()
    {
        List<ChatHistoryMessage> history = [new("user", "Show my habits."), new("assistant", "Here are your habits. Anything else?")];
        var run = await RunShortRequestAsync("Delete the Water - 710ml habit.", "en", children => [DeleteCall(children[..1])],
            changePlan: true, history: history);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.Held.Should().BeEmpty();
        run.ToolResults.SelectMany(round => round).Where(result => !result.Success).SelectMany(ErrorsOf).Should().ContainSingle()
            .Which.Code.Should().Be(ChangeListCompiler.AskNeeded);
    }

    [Theory]
    [InlineData("Here are your habits.", false)]
    [InlineData("Which Water - 710ml do you mean?", true)]
    public async Task ChangePlanAskRecords_ServerOwnedHistoryIsReadByItsAssistantTextOnly(string assistantText, bool answered)
    {
        var results = JsonSerializer.Serialize(new[] { new { title = "Water - 710ml?", note = "Anything else?" } });
        var context = ConversationTurnRecorder.BuildModelContext(assistantText, null, results, "[]");
        List<ChatHistoryMessage> history = [new("user", "Hi."), ConversationTurnRecorder.AssistantHistory(assistantText, null, context)];
        var run = await RunShortRequestAsync("Delete the Water - 710ml habit.", "en", children => [DeleteCall(children[..1])],
            changePlan: true, history: history);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.Held.Select(request => request.OperationId).Should().Equal(answered ? ["bulk_delete_habits"] : []);
    }

    [Theory]
    [InlineData("choice", false)]
    [InlineData("question", false)]
    [InlineData("choice", true)]
    public async Task ChangePlanAskRecords_ATypedAnswerToARecordedAskTurnNeedsNoQuestionAgain(string form, bool overLimit)
    {
        var ask = await RunAboutAskAsync(3, "en", form == "choice" ? ["choice", "question"] : ["question"], (children, _) => children);
        var response = overLimit
            ? ask.Result.Value with { Parts = [new ChatTextPart(new string('x', 4_200)), .. ask.Result.Value.Parts!] }
            : ask.Result.Value;
        response.AiMessage.Should().BeEmpty("an ask turn keeps its question in the block part only");
        var responseJson = JsonSerializer.Serialize(response, ChatStreamEvent.SerializerOptions);
        var context = ConversationTurnRecorder.BuildModelContext(response.AiMessage, responseJson, "[]", "[]");
        if (overLimit) context.Should().NotContain("Which one?");
        List<ChatHistoryMessage> history = [new("user", "Rename my Water - 710ml habit to Water - 1L"),
            ConversationTurnRecorder.AssistantHistory(response.AiMessage, responseJson, context)];
        var run = await RunShortRequestAsync("The first one.", "en", children => [DeleteCall(children[..1])],
            changePlan: true, history: history);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.Held.Select(request => request.OperationId).Should().Equal(["bulk_delete_habits"]);
    }

    [Fact]
    public async Task ChangePlanAskRecords_ARecordedContextOverItsLimitStillShowsTheQuestion()
    {
        const string question = "Which Water - 710ml do you mean?";
        var results = JsonSerializer.Serialize(Enumerable.Range(0, 200).Select(index => new { title = $"Habit {index}?", note = new string('x', 80) }));
        var context = ConversationTurnRecorder.BuildModelContext(question, null, results, "[]");
        context.Should().StartWith("""{"truncated":true""");
        List<ChatHistoryMessage> history =
        [
            new("user", "Delete a Water habit."),
            ConversationTurnRecorder.AssistantHistory(question, null, context)
        ];
        var run = await RunShortRequestAsync("The first one.", "en", children => [DeleteCall(children[..1])],
            changePlan: true, history: history);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.Held.Select(request => request.OperationId).Should().Equal(["bulk_delete_habits"]);
    }

    [Fact]
    public async Task ChangePlanAskRecords_ATurnWithNoAskToolIsNeverRefused()
    {
        var run = await RunShortRequestAsync("Delete the Water - 710ml habit.", "en", children => [DeleteCall(children[..1])],
            parts: false, changePlan: true);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.ToolResults.SelectMany(round => round).Where(result => result.Error == ChangeListCompiler.NotPrepared).Should().BeEmpty();
        run.Held.Select(request => request.OperationId).Should().Equal(["bulk_delete_habits"]);
    }

    [Theory]
    [InlineData("en", "Walk", "Mark the walk as done")]
    [InlineData("en", "Walk", "I did my walk today, log it")]
    [InlineData("en", "Walk", "Check off Walk for today")]
    [InlineData("pt-BR", "Caminhada", "Marca a caminhada como feita")]
    [InlineData("pt-BR", "Caminhada", "fiz a caminhada hoje, registra pra mim")]
    [InlineData("pt-BR", "Caminhada", "dá check na Caminhada de hoje")]
    public async Task ChangePlanAskRecords_ALogOfBothRecordsOfOneNamedTitleLeadsToOneAsk(string language, string title, string message)
    {
        Habit[] walks = [CreateHabit(title), CreateHabit(title)];
        var run = await ReplayTurnAsync(message, language, walks, [[LogCall(walks)], [AboutAsk(walks)]]);

        run.Held.Should().BeEmpty();
        run.ToolResults.SelectMany(round => round).Where(result => !result.Success).SelectMany(ErrorsOf).Should().ContainSingle()
            .Which.Code.Should().Be(ChangeListCompiler.AskNeeded);
        run.Issued.Should().ContainSingle();
    }

    [Theory]
    [InlineData("Mark both walks as done")]
    [InlineData("Log my walks")]
    [InlineData("Log all the walk entries")]
    public async Task ChangePlanAskRecords_WordsForSeveralRecordsNeedNoQuestion(string message)
    {
        Habit[] walks = [CreateHabit("Walk"), CreateHabit("Walk")];
        var run = await ReplayTurnAsync(message, "en", walks, [[LogCall(walks)]]);

        run.ToolResults.SelectMany(round => round).Where(result => !result.Success).Should().BeEmpty();
        run.Held.Select(request => request.OperationId).Should().Equal("bulk_log_habits");
    }

    [Theory]
    [InlineData("en", "the first 4", "Do I delete the last two or the first two? Which ones do you keep?", 0, 6)]
    [InlineData("pt-BR", "sim, os 2 últimos", "Você quer excluir os 2 últimos?", 4, 6)]
    [InlineData("pt-BR", "isso, apaga os dois últimos", "Você quer excluir os 2 últimos?", 3, 5)]
    public async Task ChangePlanAskRecords_ARequestThatTheConversationAnswersReachesAPreviewWithNoQuestion(
        string language, string message, string lastQuestion, int from, int to)
    {
        Habit[] water = [.. Enumerable.Range(0, 6).Select(_ => CreateHabit("Water - 710ml"))];
        var run = await ReplayTurnAsync(message, language, water,
            [[AboutAsk(water[from..to])], [DeleteCall(water[4..], "Delete two"), RenameCall(water[..4])]],
            [new("user", "Delete two of my Water habits."), new("assistant", lastQuestion)]);

        run.Issued.Should().BeEmpty();
        run.ToolResults[0].Should().ContainSingle().Which.Error.Should().Be("repeated_decision");
        run.Held.Select(request => request.OperationId).Should().BeEquivalentTo("bulk_delete_habits", "bulk_update_habits");
    }

    [Theory]
    [InlineData("""{"id":"ok","type":"yesNo","prompt":"Quer que eu crie?"}""")]
    [InlineData("""{"id":"ok","type":"singleChoice","prompt":"Quer que eu crie?","options":[{"id":"y","label":"Sim"},{"id":"n","label":"Não"}]}""")]
    public async Task ChangePlanAskRecords_AYesOrNoApprovalQuestionIsRefusedOnce(string question)
    {
        var ask = new AiToolCall("ask", "ask", ParseArguments(
            $$"""{"form":"question","missing_input":"preference","questions":[{{question}}]}"""));
        var run = await ReplayTurnAsync("coloca isso no app pra mim", "pt-BR", [], [[ask], [ask]]);

        run.ToolResults.Should().ContainSingle().Which.Should().ContainSingle().Which.Error.Should().Be("preview_asks_approval");
        run.Issued.Should().ContainSingle("the model can send the question again when it cannot prepare the change");
    }

    /// <summary>
    /// The image of a cinema ticket names the film, the day and the time, and the person writes "create it for me". A question
    /// with labels about a value of the new habit, before any change, asks what the preview lets the person edit: the server
    /// refuses it once, and the model can send it again when the image and the message give no value for a required field.
    /// The same question in a message with no image is issued (ChangePlanAskFormMapTests).
    /// </summary>
    [Theory]
    [InlineData("pt-BR", "cria pra mim", "habit_setup", """{"form":"choice","missing_input":"habit_setup","question":"Qual título?","options":[{"id":"film","label":"Cara-De-Barro","description":"Recomendado"},{"id":"cinema","label":"Cinesystem Pompéia"}]}""")]
    [InlineData("en", "create it for me", "preference", """{"form":"question","missing_input":"preference","questions":[{"id":"title","type":"singleChoice","prompt":"Which title?","options":[{"id":"film","label":"Cara-De-Barro","description":"Recommended"},{"id":"cinema","label":"Cinesystem Pompéia"}]}]}""")]
    public async Task ChangePlanAskRecords_AQuestionAboutANewHabitBeforeAnyChangeIsRefusedOnce(string language, string message,
        string missingInput, string arguments)
    {
        var ask = new AiToolCall("ask", "ask", ParseArguments(arguments));
        var run = await ReplayTurnAsync(message, language, [], [[ask], [ask]], image: [0x89, 0x50, 0x4E, 0x47]);

        run.ToolResults.Should().ContainSingle(missingInput).Which.Should().ContainSingle().Which.Error.Should().Be("setup_before_change");
        run.Issued.Should().ContainSingle("the model can send the question again when a required value has no sensible default");
    }

    /// <summary>
    /// On this path, preference labels any input that only the person can give. A preference question about an existing habit
    /// that the message names is no question about a new habit, so an image beside it does not refuse it.
    /// </summary>
    [Fact]
    public async Task ChangePlanAskRecords_APreferenceQuestionAboutAnExistingHabitWithAnImageIsIssued()
    {
        Habit[] gym = [CreateHabit("Gym")];
        var ask = new AiToolCall("ask", "ask", ParseArguments(
            """{"form":"choice","missing_input":"preference","question":"Which evening suits the Gym habit?","options":[{"id":"tue","label":"Tuesday 19:00"},{"id":"thu","label":"Thursday 19:00"}]}"""));
        var run = await ReplayTurnAsync("move my Gym habit to a free evening of this week", "en", gym, [[ask]], image: [0x89, 0x50, 0x4E, 0x47]);

        run.ToolResults.SelectMany(results => results).Should().NotContain(result => result.Error == "setup_before_change");
        run.Issued.Should().ContainSingle();
    }

    [Fact]
    public async Task ChangePlanAskRecords_ACheckInQuestionIsNotASetupQuestion()
    {
        var ask = new AiToolCall("ask", "ask", ParseArguments(
            """{"form":"choice","missing_input":"check_in","question":"How did today go?","options":[{"id":"good","label":"Good"},{"id":"hard","label":"Hard"}]}"""));
        var run = await ReplayTurnAsync("check in with me", "en", [], [[ask]], image: [0x89, 0x50, 0x4E, 0x47]);

        run.ToolResults.SelectMany(results => results).Should().NotContain(result => result.Error == "setup_before_change");
    }

    [Fact]
    public async Task ChangePlanAskRecords_ATypedAnswerToACardThatNamesTheTitleInItsOptionsNeedsNoQuestionAgain()
    {
        Habit[] walks = [CreateHabit("Walk"), CreateHabit("Walk")];
        var responseJson = JsonSerializer.Serialize(new ChatResponse(string.Empty, [], Parts:
            [new ChatBlockPart(AiBlockKinds.Choice, new AiChoiceBlock(Guid.NewGuid(), "Which one?",
                [new("first", "Walk"), new("second", "Walk")], false, false, DateTime.UtcNow.AddHours(1)))]),
            ChatStreamEvent.SerializerOptions);
        var context = ConversationTurnRecorder.BuildModelContext(string.Empty, responseJson, "[]", "[]");
        var run = await ReplayTurnAsync("The second one in the list", "en", walks, [[LogCall(walks[1..])]],
            [new("user", "Log it."), ConversationTurnRecorder.AssistantHistory(string.Empty, responseJson, context)]);

        run.Held.Select(request => request.OperationId).Should().Equal("bulk_log_habits");
    }

    [Theory]
    [InlineData("yesNo")]
    [InlineData("choice")]
    public async Task ChangePlanAskRecords_ARefusedYesOrNoAskDoesNotCountAsTheQuestionOfTheTurn(string form)
    {
        Habit[] walks = [CreateHabit("Walk"), CreateHabit("Walk")];
        var question = form == "yesNo"
            ? """{"id":"ok","type":"yesNo","prompt":"Log both Walk habits?"}"""
            : """{"id":"ok","type":"singleChoice","prompt":"Log both Walk habits?","options":[{"id":"y","label":"Yes"},{"id":"n","label":"No"}]}""";
        var ask = new AiToolCall("ask", "ask", ParseArguments(
            $$"""{"form":"question","missing_input":"preference","questions":[{{question}}]}"""));
        var run = await ReplayTurnAsync("Mark the walk as done", "en", walks, [[ask], [LogCall(walks)]]);

        run.ToolResults[0].Should().ContainSingle().Which.Error.Should().Be("preview_asks_approval");
        run.ToolResults[1].Where(result => !result.Success).SelectMany(ErrorsOf).Should().ContainSingle()
            .Which.Code.Should().Be(ChangeListCompiler.AskNeeded);
        run.Held.Should().BeEmpty();
    }

    [Fact]
    public async Task ChangePlanAskRecords_AnAskAboutTheRecordsAfterARefusedYesOrNoAskIsIssuedWithItsChange()
    {
        Habit[] walks = [CreateHabit("Walk"), CreateHabit("Walk")];
        var yesNo = new AiToolCall("ask", "ask", ParseArguments(
            """{"form":"question","missing_input":"preference","questions":[{"id":"ok","type":"yesNo","prompt":"Log both Walk habits?"}]}"""));
        var run = await ReplayTurnAsync("Mark the walk as done", "en", walks, [[yesNo], [AboutAsk(walks), LogCall(walks)]]);

        run.ToolResults.Should().ContainSingle().Which.Should().ContainSingle()
            .Which.Error.Should().Be("preview_asks_approval");
        run.Issued.Should().ContainSingle();
        run.Held.Should().BeEmpty();
    }

    [Fact]
    public async Task ChangePlanAskRecords_ATypedAnswerToACardOverLongTitlesNeedsNoQuestionAgain()
    {
        var title = "Read twenty pages daily";
        Habit[] books = [CreateHabit(title), CreateHabit(title)];
        var responseJson = JsonSerializer.Serialize(new ChatResponse(string.Empty, [], Parts:
            [new ChatBlockPart(AiBlockKinds.Choice, new AiChoiceBlock(Guid.NewGuid(), "Which one?",
                [.. books.Select(book => new AiBlockOption(book.Id.ToString(), "Read twenty pages d…"))],
                false, false, DateTime.UtcNow.AddHours(1)))]),
            ChatStreamEvent.SerializerOptions);
        var context = ConversationTurnRecorder.BuildModelContext(string.Empty, responseJson, "[]", "[]");
        var run = await ReplayTurnAsync("The second one in the list", "en", books, [[LogCall(books[1..])]],
            [new("user", "Log it."), ConversationTurnRecorder.AssistantHistory(string.Empty, responseJson, context)]);

        run.Held.Select(request => request.OperationId).Should().Equal("bulk_log_habits");
    }

    [Theory]
    [InlineData("en", "Walk", "Mark the walk as done",
        """{"form":"question","missing_input":"preference","questions":[{"id":"ok","type":"yesNo","prompt":"Log both Walk habits?"}]}""")]
    [InlineData("en", "Walk", "Mark the walk as done",
        """{"form":"question","missing_input":"preference","questions":[{"id":"ok","type":"singleChoice","prompt":"Log both Walk habits?","options":[{"id":"y","label":"Yes"},{"id":"n","label":"No"}]}]}""")]
    [InlineData("pt-BR", "Caminhada", "Marca a caminhada como feita",
        """{"form":"question","missing_input":"preference","questions":[{"id":"ok","type":"singleChoice","prompt":"Registrar as duas caminhadas?","options":[{"id":"s","label":"Sim"},{"id":"n","label":"Não"}]}]}""")]
    [InlineData("en", "Walk", "Mark the walk as done",
        """{"form":"choice","missing_input":"preference","question":"Log both Walk habits?","options":[{"id":"y","label":"Yes"},{"id":"n","label":"No"}]}""")]
    [InlineData("pt-BR", "Caminhada", "Marca a caminhada como feita",
        """{"form":"choice","missing_input":"preference","question":"Registrar as duas caminhadas?","options":[{"id":"s","label":"Sim"},{"id":"n","label":"Não"}]}""")]
    public async Task ChangePlanAskRecords_AYesOrNoAskBesideAChangeOnBothSameTitleRecordsIsRefusedWithAskNeeded(
        string language, string title, string message, string askJson)
    {
        Habit[] walks = [CreateHabit(title), CreateHabit(title)];
        var ask = new AiToolCall("ask", "ask", ParseArguments(askJson));
        var run = await ReplayTurnAsync(message, language, walks, [[ask, LogCall(walks)]]);

        run.Held.Should().BeEmpty();
        run.Issued.Should().ContainSingle("the refused turn asks which habits");
        var round = run.ToolResults.Should().ContainSingle().Subject;
        round.Single(result => result.Id == "ask").Error.Should().Be("preview_asks_approval");
        var refused = ErrorsOf(round.Single(result => result.Id == "log")).Should().ContainSingle().Subject;
        refused.Code.Should().Be(ChangeListCompiler.AskNeeded);
        refused.Candidates.Should().BeEquivalentTo(walks.Select(walk => walk.Id.ToString()));
    }

    [Fact]
    public async Task ChangePlanAskRecords_AnAboutAskInTheNextRoundAfterAYesOrNoAskAndBothChangeIssuesOneCard()
    {
        Habit[] walks = [CreateHabit("Walk"), CreateHabit("Walk")];
        var yesNo = new AiToolCall("ask", "ask", ParseArguments(
            """{"form":"question","missing_input":"preference","questions":[{"id":"ok","type":"yesNo","prompt":"Log both Walk habits?"}]}"""));
        var run = await ReplayTurnAsync("Mark the walk as done", "en", walks, [[yesNo, LogCall(walks)], [AboutAsk(walks)]]);

        run.Held.Should().BeEmpty();
        var round = run.ToolResults.Should().ContainSingle().Subject;
        round.Single(result => result.Id == "ask").Error.Should().Be("preview_asks_approval");
        ErrorsOf(round.Single(result => result.Id == "log")).Should().ContainSingle().Which.Code.Should().Be(ChangeListCompiler.AskNeeded);
        run.Issued.Should().ContainSingle().Subject.ReadDefinition().Options.Select(option => option.Id)
            .Should().BeEquivalentTo(walks.Select(walk => walk.Id.ToString()));
    }

    [Theory]
    [InlineData("ask_invalid_arguments")]
    [InlineData("unknown_record")]
    [InlineData("too_many_candidates")]
    [InlineData("ask_form_unsupported")]
    public async Task ChangePlanAskRecords_AFailedAskBesideAChangeOnBothSameTitleRecordsRefusesTheChangeWithAskNeeded(string askError)
    {
        var count = askError == "too_many_candidates" ? 11 : 2;
        Habit[] walks = [.. Enumerable.Range(0, count).Select(_ => CreateHabit("Walk"))];
        var ask = askError switch
        {
            "ask_invalid_arguments" => AboutAsk(walks[..1]),
            "unknown_record" => new AiToolCall("ask", "ask", JsonSerializer.SerializeToElement(new
            {
                form = "choice",
                missing_input = "record_selection",
                question = "Which one?",
                about = new[] { walks[0].Id.ToString(), Guid.NewGuid().ToString() }
            })),
            "too_many_candidates" => AboutAsk(walks),
            _ => new AiToolCall("ask", "ask", ParseArguments(
                """{"form":"pickList","missing_input":"bulk_selection","title":"Walk","action":"log_habits","items":[{"id":"a","label":"Walk","arguments":{"habit_id":"a"}}]}"""))
        };
        var run = await ReplayTurnAsync("Mark the walk as done", "en", walks, [[ask, LogCall(walks)]]);

        run.Held.Should().BeEmpty();
        run.Issued.Should().HaveCount(count > 10 ? 0 : 1, "the refused turn asks which habits when a card holds them");
        var round = run.ToolResults.Should().ContainSingle().Subject;
        round.Single(result => result.Id == "ask").Error.Should().Be(askError);
        var refused = ErrorsOf(round.Single(result => result.Id == "log")).Should().ContainSingle().Subject;
        refused.Code.Should().Be(ChangeListCompiler.AskNeeded);
        refused.Candidates.Should().BeEquivalentTo(walks.Select(walk => walk.Id.ToString()));
    }

    [Fact]
    public async Task ChangePlanAskRecords_WordsForSeveralBesideAYesOrNoAskStillRunTheChange()
    {
        Habit[] walks = [CreateHabit("Walk"), CreateHabit("Walk")];
        var yesNo = new AiToolCall("ask", "ask", ParseArguments(
            """{"form":"question","missing_input":"preference","questions":[{"id":"ok","type":"yesNo","prompt":"Log both Walk habits?"}]}"""));
        var run = await ReplayTurnAsync("Mark both Walk habits as done", "en", walks, [[yesNo, LogCall(walks)]]);

        run.Issued.Should().BeEmpty();
        run.ToolResults.Should().ContainSingle().Which.Single(result => result.Id == "ask").Error.Should().Be("preview_asks_approval");
        run.Held.Select(request => request.OperationId).Should().Equal("bulk_log_habits");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangePlanAskRecords_ACardAnswerAllowsAChangeOnTheChosenRecordWithOrWithoutARepeatedAsk(bool repeatedAsk)
    {
        Habit[] walks = [CreateHabit("Walk"), CreateHabit("Walk")];
        _unitOfWork.PassThroughTransactions<Result<PreparedAiBlockAnswer>>();
        var block = IssuedAiBlock.Create(UserId, new("choice", "Which walk?",
            [.. walks.Select((habit, index) => new AiBlockOption(habit.Id.ToString(), habit.Title, $"{index + 1} of 2"))], []));
        _blockStore.GetAsync(block.Id, UserId, Arg.Any<CancellationToken>()).Returns(block);
        _blockStore.MarkAnsweredAsync(block.Id, UserId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(call => { block.MarkAnswered(call.ArgAt<DateTime>(2)); return true; });
        _blockStore.CheckpointAnswerAsync(block.Id, UserId, Arg.Any<DateTime>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(true);
        AiToolCall[] calls = repeatedAsk ? [AboutAsk(walks), LogCall(walks[1..])] : [LogCall(walks[1..])];

        var run = await ReplayTurnAsync("Answer", "en", walks, [calls], blockAnswer: new(block.Id, [walks[1].Id.ToString()]));

        run.Issued.Should().BeEmpty();
        if (repeatedAsk)
            run.ToolResults.Should().ContainSingle().Which.Single(result => result.Id == "ask").Error.Should().Be("repeated_decision");
        run.Held.Select(request => request.OperationId).Should().Equal("bulk_log_habits");
        HeldRecordIds(run).Should().Equal(walks[1].Id.ToString());
    }

    [Fact]
    public async Task ChangePlanAskRecords_AnOrderAnswerAllowsChangesBesideARepeatedAskInOneResponse()
    {
        Habit[] water = [.. Enumerable.Range(0, 6).Select(_ => CreateHabit("Water - 710ml"))];
        var run = await ReplayTurnAsync("the first 4", "en", water,
            [[AboutAsk(water), DeleteCall(water[4..], "Delete two"), RenameCall(water[..4])]],
            [new("user", "Delete two of my Water habits."), new("assistant", "Do I delete the last two or the first two? Which ones do you keep?")]);

        run.Issued.Should().BeEmpty();
        run.ToolResults.Should().ContainSingle().Which.Single(result => result.Id == "ask").Error.Should().Be("repeated_decision");
        run.Held.Select(request => request.OperationId).Should().BeEquivalentTo("bulk_delete_habits", "bulk_update_habits");
    }

    private sealed record ReplayedTurn(List<AgentExecuteOperationRequest> Held, List<IssuedAiBlock> Issued,
        List<IReadOnlyList<AiToolCallResult>> ToolResults, Result<ChatResponse> Result);

    private static AiToolCall LogCall(IEnumerable<Habit> habits) => new("bulk_log_habits", "log",
        JsonSerializer.SerializeToElement(new { habit_ids = habits.Select(habit => habit.Id) }));

    private static AiToolCall AboutAsk(IEnumerable<Habit> habits) => new("ask", "ask", JsonSerializer.SerializeToElement(new
    {
        form = "choice",
        missing_input = "record_selection",
        question = "Which one?",
        about = habits.Select(habit => habit.Id.ToString())
    }));

    /// <summary>One <c>ai_change_plan</c> turn in which the model sends the recorded calls of each round, then text.</summary>
    private async Task<ReplayedTurn> ReplayTurnAsync(string message, string language, Habit[] habits, AiToolCall[][] rounds,
        List<ChatHistoryMessage>? history = null, AiBlockAnswer? blockAnswer = null, List<string?>? feedbacks = null, byte[]? image = null,
        string[]? partKinds = null, string? firstReply = null, bool blockFirst = false, IAiTool[]? reads = null)
    {
        if (blockFirst) EnableChangePlan(FeatureFlagKeys.AiBlockFirst);
        else EnableChangePlan();
        var user = User.Create("Reader", "reader@example.test").Value;
        user.SetLanguage(language);
        SetupUserAndPayGate(user);
        SetupSelectionHabits(habits);
        var query = new QueryHabitsTool(_habitRepo, _userRepo, _userDateService, _scheduleLogReader);
        var delete = new BulkDeleteHabitsTool(_mediator, _habitRepo);
        var update = new BulkUpdateHabitsTool(_mediator);
        var log = new BulkLogHabitsTool(_mediator, _habitRepo, _userDateService,
            new BulkHabitReplayPlanner(Substitute.For<IIdempotencyContext>(), Substitute.For<IIdempotencyStore>(), _unitOfWork));
        var handler = CreateHandler([query, delete, update, log, RealAskTool(), .. reads ?? []]);
        var held = HoldSelectionReplayWrites(query, delete, update, log);
        var issued = new List<IssuedAiBlock>();
        _blockStore.AddAsync(Arg.Do<IssuedAiBlock>(issued.Add), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        var replies = rounds.Select(calls => new AiResponse { ConversationContext = TestConversationContext, ToolCalls = calls })
            .Append(new AiResponse { TextMessage = "Ready." }).ToArray();
        if (firstReply is not null) replies[0] = replies[0] with { TextMessage = firstReply };
        SetupAiResponse(replies[0]);
        var toolResults = new List<IReadOnlyList<AiToolCallResult>>();
        var next = 1;
        _aiIntentService.ContinueWithToolResultsAsync(Arg.Any<AiConversationContext>(),
                Arg.Do<IReadOnlyList<AiToolCallResult>>(results => toolResults.Add([.. results])),
                Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var conversation = call.ArgAt<AiConversationContext>(0);
                feedbacks?.Add(conversation.ResponseValidationFeedback);
                conversation.ResponseValidationFeedback = null;
                return Result.Success(replies[Math.Min(next++, replies.Length - 1)]);
            });

        var result = await handler.Handle(new ProcessUserChatCommand(UserId, message, History: history, BlockAnswer: blockAnswer,
            ImageData: image, ImageMimeType: image is null ? null : "image/png",
            ClientContext: new(SupportsParts: true, PartKinds: partKinds ?? ["habitList", "choice", "question"],
                SupportsHabitListCard: true, SupportsDatedHabitListCard: true)), default);

        result.IsSuccess.Should().BeTrue(result.Error);
        return new(held, issued, toolResults, result);
    }
}
