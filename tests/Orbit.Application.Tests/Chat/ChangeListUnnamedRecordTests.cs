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
/// An edit of a habit that the request does not name (thomasluizon/orbit-tickets#2896). "bota ler 21h todo dia" asks for a new
/// reading habit, and the model moved the water habit to 21:00 in its place.
/// </summary>
public partial class ProcessUserChatCommandHandlerTests
{
    private static AiToolCall MoveTo(Habit habit, string time) => new("bulk_update_habits", "update", JsonSerializer.SerializeToElement(new
    {
        filter = new { habit_ids = new[] { habit.Id } },
        updates = new { due_time = time }
    }));

    private static ChangeError[] ListErrors(ReplayedTurn run) =>
        [.. run.ToolResults.SelectMany(round => round).Where(result => !result.Success && result.Name != "ask").SelectMany(ErrorsOf)];

    [Theory]
    [InlineData("pt-BR", "bota ler 21h todo dia")]
    [InlineData("en", "read every day at 9pm")]
    [InlineData("en", "run twice a week")]
    public async Task UnnamedRecord_AnEditOfAHabitThatTheMessageDoesNotNameIsRefusedOnce(string language, string message)
    {
        Habit[] habits = language == "en" ? [CreateHabit("Water"), CreateHabit("Walk")] : [CreateHabit("Beber água"), CreateHabit("Caminhada")];

        var run = await ReplayTurnAsync(message, language, habits, [[MoveTo(habits[0], "21:00")], [MoveTo(habits[0], "21:00")]]);

        ListErrors(run).Should().ContainSingle().Which.Should().Match<ChangeError>(error => error.Code == "record_not_named"
            && error.Message.Contains("send a create change for it"));
        HeldRecordIds(run).Should().Equal(habits[0].Id.ToString());
    }

    [Theory]
    [InlineData("en", "walk the dog every day late afternoon", "17:00")]
    [InlineData("en", "walk with my dog at 6pm", "18:00")]
    [InlineData("pt-BR", "caminhar com o cachorro todo dia no fim da tarde", "17:00")]
    public async Task UnnamedRecord_AnActivityWithItsOwnObjectDoesNotNameTheHabitOfItsVerb(string language, string message, string time)
    {
        Habit[] habits = language == "en" ? [CreateHabit("Water"), CreateHabit("Walk")] : [CreateHabit("Beber água"), CreateHabit("Caminhada")];

        var run = await ReplayTurnAsync(message, language, habits, [[MoveTo(habits[1], time)]]);

        ListErrors(run).Should().ContainSingle().Which.Code.Should().Be("record_not_named");
        HeldRecordIds(run).Should().BeEmpty();
    }

    [Theory]
    [InlineData("pt-BR", "vou na academia de 2a 4a e 6a.. marca ai", true)]
    [InlineData("en", "gym on mon, wed and fri.. mark it", true)]
    [InlineData("pt-BR", "fiz a caminhada segunda", false)]
    [InlineData("en", "mark everything of monday, all done", false)]
    [InlineData("en", "done, mark it", false)]
    public async Task UnnamedRecord_ALogOfAHabitThatTheMessageDoesNotNameIsRefusedOnce(string language, string message, bool refused)
    {
        Habit[] habits = language == "en" ? [CreateHabit("Water"), CreateHabit("Walk")] : [CreateHabit("Beber água"), CreateHabit("Caminhada")];
        var record = new AiToolCall("bulk_log_habits", "record", JsonSerializer.SerializeToElement(new { habit_ids = new[] { habits[1].Id } }));

        var run = await ReplayTurnAsync(message, language, habits, [[record], [record]]);

        ListErrors(run).Select(error => error.Code).Should().Equal(refused ? ["record_not_named"] : Array.Empty<string>());
        HeldRecordIds(run).Should().Equal(habits[1].Id.ToString());
    }

    [Theory]
    [InlineData("pt-BR", "Conta quantas vezes completei Beber água nos últimos sete dias", true)]
    [InlineData("en", "how many times did I do Water this week?", true)]
    [InlineData("pt-BR", "marca Beber água", false)]
    [InlineData("en", "log Water for today", false)]
    public async Task CountQuestion_ALogForAQuestionAboutACountIsRefusedOnce(string language, string message, bool refused)
    {
        Habit[] habits = language == "en" ? [CreateHabit("Water"), CreateHabit("Walk")] : [CreateHabit("Beber água"), CreateHabit("Caminhada")];
        var record = new AiToolCall("bulk_log_habits", "record", JsonSerializer.SerializeToElement(new { filter = new { search = habits[0].Title } }));

        var run = await ReplayTurnAsync(message, language, habits, [[record], [record]]);

        ListErrors(run).Select(error => error.Code).Should().Equal(refused ? ["count_asked"] : Array.Empty<string>());
    }

    [Fact]
    public async Task UnnamedRecord_ASkipOfAHabitThatTheMessageDoesNotNameIsRefused()
    {
        var skip = new BulkSkipHabitsTool(_mediator, _habitRepo, _userDateService,
            new BulkHabitReplayPlanner(Substitute.For<IIdempotencyContext>(), Substitute.For<IIdempotencyStore>(), _unitOfWork));

        var run = await RunChangeListAsync("en",
            children => ChangeList(null, true, ("skip", skip.Name, new { habit_ids = new[] { children[0].Id } })),
            _ => [Text("en")], message: "no gym on monday", tools: [skip]);

        run.ToolResults[0].Where(result => !result.Success).SelectMany(ErrorsOf).Should().ContainSingle().Which.Code.Should().Be("record_not_named");
    }

    [Theory]
    [InlineData("walk the dog every day", "Walk", false)]
    [InlineData("walk the dog at 6pm", "Walk the dog", true)]
    [InlineData("walk the dog daily and move my walk to 7pm", "Walk", true)]
    [InlineData("walk the same days at 7pm", "Walk", true)]
    [InlineData("caminhada às 19h", "Caminhada", true)]
    [InlineData("ler o livro todo dia", "Ler", false)]
    [InlineData("vou na academia de 2a 4a e 6a", "Hora de dormir e ler", false)]
    [InlineData("read every day", "Water", false)]
    public void NamedHabitWords_FindsAHabitOnlyByAWordThatOpensNoOtherActivity(string message, string title, bool named) =>
        NamedHabitWords.Name(message, [title]).Should().Be(named);

    [Theory]
    [InlineData("daily stretch + journal + tea", true, "Stretch", "Write in my journal", "Drink tea")]
    [InlineData("read books and the news every day", true, "Read books", "Read the news")]
    [InlineData("read every day", false, "Read books", "Read the news")]
    [InlineData("daily stretch + journal", false, "Stretch", "Write in my journal", "Drink tea")]
    public void NamedHabitWords_NameEachApart_NeedsAWordOfItsOwnForEachTitle(string message, bool named, params string[] titles) =>
        NamedHabitWords.NameEachApart(message, titles).Should().Be(named);

    [Fact]
    public async Task UnnamedRecord_AReadOfASimilarHabitDoesNotNameIt()
    {
        Habit[] habits = [CreateHabit("Beber água"), CreateHabit("Caminhada")];
        var read = new AiToolCall("query_habits", "read", JsonSerializer.SerializeToElement(new { search = "caminhada" }));

        var run = await ReplayTurnAsync("todo dia no fim da tarde levo o cachorro pra andar, coloca ai", "pt-BR", habits,
            [[read], [MoveTo(habits[1], "18:00")]]);

        ListErrors(run).Should().ContainSingle().Which.Code.Should().Be("record_not_named");
        HeldRecordIds(run).Should().BeEmpty();
    }

    [Fact]
    public async Task UnnamedRecord_TheCreateAfterTheRefusalIsHeldWithOnePreview()
    {
        var create = new BulkCreateHabitsTool(_mediator);
        var single = new CreateHabitTool(_userDateService, _mediator);
        var recorded = new
        {
            request_actions = new[] { "create" },
            habits = new[]
            {
                new
                {
                    suggested_fields = new[] { "due_time", "emoji" }, title = "Ler", emoji = "📚", frequency_unit = "Day",
                    frequency_quantity = 1, due_time = "21:00", is_bad_habit = false, is_general = false, is_flexible = false,
                    reminder_enabled = (bool?)null, reminder_times = (int[]?)null
                }
            }
        };
        var offers = new AgentClientContext(SupportsParts: true, SupportsPendingOperationChanges: true,
            SupportsProactiveOffers: true, ConversationId: Guid.NewGuid());
        _userDateService.GetUserTimeZoneAsync(UserId, Arg.Any<CancellationToken>()).Returns(TimeZoneInfo.Utc);

        var run = await RunChangeListAsync("pt-BR",
            children => ChangeList(null, true, ("update", "bulk_update_habits",
                new { filter = new { habit_ids = new[] { children[0].Id.ToString() } }, updates = new { due_time = "21:00" } })),
            _ => [ChangeList(null, true, ("create", create.Name, recorded)), Text("pt-BR")],
            arrange: (store, _) => HoldWritesIn(store, offers, create, single),
            message: "bota ler 21h todo dia", tools: [create, single]);

        run.ToolResults[0].Where(result => !result.Success).SelectMany(ErrorsOf).Should().ContainSingle()
            .Which.Code.Should().Be("record_not_named");
        var item = run.Result.Value.PendingOperations.Should().ContainSingle().Subject.Items.Should().ContainSingle().Subject;
        item.Fields.Single(field => field.Field == "title").NewValue.Should().Be("Ler");
        item.Fields.Single(field => field.Field == "due_time").Provenance.Should().Be("requested");
    }

    [Theory]
    [InlineData("en", "walk at 19:00 from now on", true)]
    [InlineData("pt-BR", "caminhada -> 19h", true)]
    [InlineData("en", "add another walk at 19:00", false)]
    [InlineData("en", "walk at 20:00 from now on", false)]
    public async Task ExistingTitle_ACreateForTheHabitThatTheMessageNamesIsHeldAsItsEdit(string language, string message, bool edited)
    {
        Habit[] habits = language == "en" ? [CreateHabit("Water"), CreateHabit("Walk")] : [CreateHabit("Beber água"), CreateHabit("Caminhada")];
        var create = new AiToolCall("bulk_create_habits", "create", JsonSerializer.SerializeToElement(new
        {
            orbit_write_complete = true,
            request_actions = new[] { "create" },
            habits = new[] { new { title = habits[1].Title, frequency_unit = "Day", frequency_quantity = 1, due_time = "19:00", reminder_enabled = true, reminder_times = new[] { 15 } } }
        }));

        var run = await ReplayTurnAsync(message, language, habits, [[create]], reads: [new BulkCreateHabitsTool(_mediator)]);

        ListErrors(run).Select(error => error.Code).Should().Equal(edited ? Array.Empty<string>() : ["title_exists"]);
        if (!edited) return;
        HeldRecordIds(run).Should().Equal(habits[1].Id.ToString());
        var held = run.Held.Should().ContainSingle().Subject;
        held.OperationId.Should().Be("bulk_update_habits");
        JsonSerializer.Serialize(held.Arguments).Should().Contain("19:00").And.NotContain("reminder").And.NotContain("frequency");
    }

    [Theory]
    [InlineData("i can only walk Tuesdays and Thursdays, update it", true)]
    [InlineData("do I walk only on Tuesdays?", false)]
    [InlineData("show my walk", false)]
    public async Task NamedHabitEdit_AReadInTheFirstRoundDoesNotEndARequestForAChange(string message, bool continues)
    {
        Habit[] habits = [CreateHabit("Water"), CreateHabit("Walk")];
        var read = new AiToolCall("query_habits", "read", ParseArguments("""{"for_selection":false,"search":"Walk","orbit_read_complete":true}"""));

        var run = await ReplayTurnAsync(message, "en", habits, [[read], [UpdateDays(habits[1])]], blockFirst: true);

        run.Held.Should().HaveCount(continues ? 1 : 0);
    }

    [Fact]
    public async Task ExistingTitle_ACreateOfAHabitThatExistsIsRefusedOnce()
    {
        var create = new BulkCreateHabitsTool(_mediator);
        AiResponse Again(Habit[] children) => ChangeList(null, true, ("create", create.Name, new
        {
            request_actions = new[] { "create" },
            habits = new[] { new { title = children[0].Title, frequency_unit = "Day", frequency_quantity = 1, due_time = "19:00" } }
        }));

        var run = await RunChangeListAsync("en", Again, children => [Again(children), Text("en")],
            message: "walk at 19:00 from now on", tools: [create]);

        run.ToolResults[0].Where(result => !result.Success).SelectMany(ErrorsOf).Should().ContainSingle().Which.Code.Should().Be("title_exists");
        run.ToolResults[1].Where(result => !result.Success).SelectMany(ErrorsOf).Should().NotContain(error => error.Code == "title_exists");
    }

    [Theory]
    [InlineData("en", "walk only on tuesdays and thursdays", false)]
    [InlineData("en", "move my walk to 7pm", true)]
    [InlineData("en", "walk -> 19h", true)]
    [InlineData("pt-BR", "caminhada só terça e quinta", false)]
    [InlineData("pt-BR", "só consigo caminhar de 3a e 5a, ajusta ai", false)]
    [InlineData("pt-BR", "caminhada -> 19h", true)]
    [InlineData("pt-BR", "coloca minha caminhada às 19 horas", true)]
    public async Task UnnamedRecord_AnEditOfTheHabitThatTheMessageNamesIsHeldAtTheFirstCall(string language, string message, bool time)
    {
        Habit[] habits = language == "en" ? [CreateHabit("Water"), CreateHabit("Walk")] : [CreateHabit("Beber água"), CreateHabit("Caminhada")];

        var run = await ReplayTurnAsync(message, language, habits, [[time ? MoveTo(habits[1], "19:00") : UpdateDays(habits[1])]]);

        ListErrors(run).Should().BeEmpty();
        HeldRecordIds(run).Should().Equal(habits[1].Id.ToString());
    }

    [Fact]
    public async Task UnnamedRecord_AnEditAfterAnEarlierMessageIsHeld()
    {
        Habit[] habits = [CreateHabit("Water"), CreateHabit("Walk")];

        var run = await ReplayTurnAsync("every day at 9pm", "en", habits, [[MoveTo(habits[0], "21:00")]],
            [new("user", "Which habit?"), new("assistant", "Water or Walk")]);

        ListErrors(run).Should().BeEmpty();
        HeldRecordIds(run).Should().Equal(habits[0].Id.ToString());
    }

    [Fact]
    public async Task UnnamedRecord_AMessageWithNoScheduleAndNoTimeIsHeld()
    {
        Habit[] habits = [CreateHabit("Water"), CreateHabit("Walk")];

        var run = await ReplayTurnAsync("rename it to Hydrate", "en", habits, [[MoveTo(habits[0], "21:00")]]);

        ListErrors(run).Should().BeEmpty();
        HeldRecordIds(run).Should().Equal(habits[0].Id.ToString());
    }
}
