using System.Text.Json;
using FluentAssertions;
using Orbit.Domain.Entities;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>
/// The questions that a clear create or rename request does not need (thomasluizon/orbit-tickets#2896). The server refuses
/// each one once, and the model writes the change in the same turn.
/// </summary>
public partial class ProcessUserChatCommandHandlerTests
{
    private const string PlainCard = """{"form":"choice","missing_input":"preference","question":"Which one?","options":[{"id":"a","label":"Option A"},{"id":"b","label":"Option B"}]}""";

    private static AiToolCall PlainAsk(string arguments = PlainCard) => new("ask", "ask", ParseArguments(arguments));

    private static AiToolCall UpdateDays(Habit habit) => new("bulk_update_habits", "update", JsonSerializer.SerializeToElement(new
    {
        filter = new { habit_ids = new[] { habit.Id } },
        updates = new { days = new[] { "Tuesday", "Thursday" } }
    }));

    private static string RefusalOf(ReplayedTurn run, string code)
    {
        var result = run.ToolResults.SelectMany(round => round).Should().ContainSingle(item => item.Name == "ask" && item.Error == code).Subject;
        return JsonSerializer.Serialize(result.Payload);
    }

    [Theory]
    [InlineData("en", "run twice a week")]
    [InlineData("en", "daily reading 21:00")]
    [InlineData("en", "i want to read at 9 in the evening each day")]
    [InlineData("pt-BR", "o caminhão do lixo vem segunda quarta e sexta ... o da reciclagem só quinta. coloca isso")]
    [InlineData("pt-BR", "bota ler 21h todo dia")]
    [InlineData("pt-BR", "correr 2x por semana")]
    public async Task UnneededAsk_ARequestThatStatesItsScheduleRefusesAQuestionAboutExistingHabits(string language, string message)
    {
        Habit[] habits = language == "en" ? [CreateHabit("Water"), CreateHabit("Walk")] : [CreateHabit("Beber água"), CreateHabit("Caminhada")];

        var run = await ReplayTurnAsync(message, language, habits, [[RecordsAsk("Which one?", habits[0].Id, habits[1].Id)]]);

        RefusalOf(run, "request_is_complete").Should().Contain("Never offer an existing habit for a new activity");
    }

    [Theory]
    [InlineData("run twice a week")]
    [InlineData("daily reading 21:00")]
    public async Task UnneededAsk_ARequestThatStatesItsScheduleRefusesAQuestionWithTwoPlainLabels(string message)
    {
        var run = await ReplayTurnAsync(message, "en", [CreateHabit("Water"), CreateHabit("Walk")], [[PlainAsk()]]);

        RefusalOf(run, "request_is_complete");
    }

    [Fact]
    public async Task UnneededAsk_AnUpdateByAnotherFormOfTheNameIsLeftOpenToTheUpdateAndTheCreate()
    {
        Habit[] habits = [CreateHabit("Beber água"), CreateHabit("Caminhada")];

        var run = await ReplayTurnAsync("só consigo caminhar de 3a e 5a, ajusta ai", "pt-BR", habits,
            [[PlainAsk()], [UpdateDays(habits[1])]]);

        RefusalOf(run, "request_is_complete").Should().ContainAll("send the update of that habit", "send the create change");
        run.Held.Select(request => request.OperationId).Should().Equal("bulk_update_habits");
        HeldRecordIds(run).Should().Equal(habits[1].Id.ToString());
    }

    [Theory]
    [InlineData("pt-BR", "caminhada só terça e quinta", "Caminhada")]
    [InlineData("en", "walk is now run.. change the name", "Walk")]
    public async Task UnneededAsk_ACardThatOffersTheNamedHabitBesideAnotherIsRefusedWithThatHabit(string language, string message, string title)
    {
        Habit[] habits = language == "en" ? [CreateHabit("Water"), CreateHabit("Walk")] : [CreateHabit("Beber água"), CreateHabit("Caminhada")];

        var run = await ReplayTurnAsync(message, language, habits, [[RecordsAsk("Which one?", habits[0].Id, habits[1].Id)]]);

        var payload = RefusalOf(run, "record_already_named");
        payload.Should().Contain($"\"title\":\"{title}\"").And.Contain(habits[1].Id.ToString()).And.NotContain(habits[0].Id.ToString());
    }

    [Theory]
    [InlineData("muda a caminhada pra ter e qui", true)]
    [InlineData("quero mudar um hábito", false)]
    public async Task UnneededAsk_ACardWithOneHabitIsRefusedOnlyWhenTheMessageNamesIt(string message, bool refused)
    {
        Habit[] habits = [CreateHabit("Beber água"), CreateHabit("Caminhada")];
        var card = PlainAsk($$"""{"form":"choice","missing_input":"record_selection","question":"Qual Caminhada você quer alterar?","options":[{"id":"{{habits[1].Id}}","label":"Caminhada"},{"id":"other","label":"Outra"}],"allowFreeText":true}""");

        var run = await ReplayTurnAsync(message, "pt-BR", habits, [[card]]);

        if (refused) RefusalOf(run, "record_already_named").Should().Contain(habits[1].Id.ToString());
        else run.Issued.Should().ContainSingle();
    }

    [Theory]
    [InlineData("tira o Beber água e a Caminhada também", true, true)]
    [InlineData("tira o Beber água e a Caminhada também", false, false)]
    [InlineData("tira os hábitos que não uso", true, false)]
    public async Task UnneededAsk_ACardThatTakesSeveralIsRefusedWhenTheMessageNamesEachHabit(string message, bool several, bool refused)
    {
        Habit[] habits = [CreateHabit("Beber água"), CreateHabit("Caminhada")];
        var card = PlainAsk($$"""{"form":"choice","missing_input":"record_selection","question":"Quais hábitos você quer excluir?","about":["{{habits[0].Id}}","{{habits[1].Id}}"],"several":{{(several ? "true" : "false")}},"allowFreeText":false}""");

        var run = await ReplayTurnAsync(message, "pt-BR", habits, [[card]]);

        if (refused) RefusalOf(run, "record_already_named").Should().ContainAll(habits.Select(habit => habit.Id.ToString()));
        else run.Issued.Should().ContainSingle();
    }

    [Theory]
    [InlineData("wipe water + walk", true)]
    [InlineData("wipe them", false)]
    public async Task UnneededAsk_ACardThatAsksWhatAWordMeansIsRefusedOnceWithTheNamedHabits(string message, bool refused)
    {
        Habit[] habits = [CreateHabit("Water"), CreateHabit("Walk"), CreateHabit("Read")];
        var card = PlainAsk("""{"form":"choice","missing_input":"record_selection","question":"What do you mean by wipe?","options":[{"id":"delete","label":"Delete them"},{"id":"log","label":"Mark done"},{"id":"skip","label":"Skip today"}]}""");

        var run = await ReplayTurnAsync(message, "en", habits, [[card], [card]]);

        if (refused) RefusalOf(run, "record_already_named").Should().ContainAll(habits[..2].Select(habit => habit.Id.ToString())).And.NotContain(habits[2].Id.ToString());
        run.Issued.Should().ContainSingle();
    }

    [Theory]
    [InlineData("Delete permanently", "Keep it", true)]
    [InlineData("Excluir de vez", "Manter", true)]
    [InlineData("Morning", "Evening", false)]
    public async Task UnneededAsk_ACardThatAsksToApproveADeleteIsRefused(string first, string second, bool refused)
    {
        var card = PlainAsk($$"""{"form":"choice","missing_input":"check_in","question":"Permanently delete the “Walk” habit?","options":[{"id":"a","label":"{{first}}"},{"id":"b","label":"{{second}}"}]}""");

        var run = await ReplayTurnAsync("please take walking off my list for good", "en", [CreateHabit("Water"), CreateHabit("Walk")], [[card]]);

        if (refused) RefusalOf(run, "preview_asks_approval");
        else run.Issued.Should().ContainSingle();
    }

    [Fact]
    public async Task UnneededAsk_ALabelCardThatNamesTheHabitByItsTitleIsRefusedWithThatHabit()
    {
        Habit[] habits = [CreateHabit("Water"), CreateHabit("Walk")];
        var card = PlainAsk("""{"form":"choice","missing_input":"record_selection","question":"Which?","options":[{"id":"a","label":"Water"},{"id":"b","label":"Walk"}]}""");

        var run = await ReplayTurnAsync("rename the walk one to run pls", "en", habits, [[card]]);

        RefusalOf(run, "record_already_named").Should().Contain(habits[1].Id.ToString());
    }

    [Theory]
    [InlineData("run twice a week")]
    [InlineData("caminhada só terça e quinta")]
    public async Task UnneededAsk_TheSameQuestionSentAgainIsIssued(string message)
    {
        Habit[] habits = [CreateHabit("Water"), CreateHabit("Caminhada")];
        var ask = RecordsAsk("Which one?", habits[0].Id, habits[1].Id);

        var run = await ReplayTurnAsync(message, "en", habits, [[ask], [ask]]);

        run.ToolResults.SelectMany(round => round).Count(item => item.Name == "ask" && !item.Success).Should().Be(1);
        run.Issued.Should().ContainSingle();
    }

    [Fact]
    public async Task UnneededAsk_AYesOrNoQuestionSentAgainGetsTheRuleOfAStatedScheduleOnce()
    {
        var ask = PlainAsk("""{"form":"question","missing_input":"preference","questions":[{"type":"yesNo","id":"time","prompt":"What time would you like the reminder on Thursdays?","allowFreeText":true}]}""");

        var run = await ReplayTurnAsync("can u remind my list about recycling on Thursdays each week", "en", [CreateHabit("Water")], [[ask], [ask], [ask]]);

        run.ToolResults.SelectMany(round => round).Select(result => result.Error).Should().Equal("preview_asks_approval", "request_is_complete");
        run.Issued.Should().ContainSingle();
    }

    [Theory]
    [InlineData("en", "dont let me forget the light bill tomorrow..", "What time should I remind you to pay the light bill?", true)]
    [InlineData("pt-BR", "não me deixa esquecer o boleto da luz amanha..", "Que horário você quer para eu te lembrar do boleto?", true)]
    [InlineData("en", "what should I do tomorrow?", "Which part of the day matters most?", false)]
    [InlineData("en", "dont let me forget the light bill", "What time should I remind you?", false)]
    [InlineData("en", "remind me of Water tomorrow", "What time should I remind you?", false)]
    public async Task UnneededAsk_AOneTimeTaskWithItsDayRefusesAQuestionAboutItsReminderOnce(string language, string message, string question, bool refused)
    {
        var card = PlainAsk($$"""{"form":"choice","missing_input":"preference","question":"{{question}}","options":[{"id":"morning","label":"Morning"},{"id":"evening","label":"Evening"}],"allowFreeText":true}""");

        var run = await ReplayTurnAsync(message, language, [CreateHabit("Water"), CreateHabit("Walk")], refused ? [[card], [card]] : [[card]]);

        run.ToolResults.SelectMany(round => round).Select(result => result.Error).Should().Equal(refused ? ["request_is_complete"] : Array.Empty<string>());
        run.Issued.Should().ContainSingle();
    }

    [Theory]
    [InlineData("coloca minha caminhada às 19 horas", "Que horas você quer receber o lembrete?", true)]
    [InlineData("can you set my walk for 7pm?", "What time should I set for Walk?", true)]
    [InlineData("muda a hora da caminhada", "Que horas você quer receber o lembrete?", false)]
    [InlineData("coloca minha caminhada às 19 horas", "Qual caminhada você quer mudar?", false)]
    public async Task UnneededAsk_AQuestionAboutATimeIsRefusedOnceWhenTheMessageStatesAClockTime(string message, string question, bool refused)
    {
        var card = PlainAsk($$"""{"form":"question","missing_input":"preference","questions":[{"type":"slider","id":"reminder_time","prompt":"{{question}}","min":0,"max":1440,"step":15,"unit":"minutos"}]}""");

        var run = await ReplayTurnAsync(message, "pt-BR", [CreateHabit("Walk"), CreateHabit("Caminhada")], refused ? [[card], [card]] : [[card]]);

        run.ToolResults.SelectMany(round => round).Select(result => result.Error).Should().Equal(refused ? ["request_is_complete"] : Array.Empty<string>());
        run.Issued.Should().ContainSingle();
    }

    [Theory]
    [InlineData("muda a caminhada pra ter e qui", "Terça", "Quinta", true)]
    [InlineData("a caminhada .. agora só terça e quinta", "Terça-feira", "Quinta-feira", true)]
    [InlineData("tira a caminhada da terça", "Segunda", "Quinta", false)]
    [InlineData("muda os dias da caminhada", "Terça", "Quinta", false)]
    public async Task UnneededAsk_AQuestionThatOffersTheDaysOfTheMessageIsRefusedOnce(string message, string first, string second, bool refused)
    {
        var card = PlainAsk($$"""{"form":"question","missing_input":"record_selection","questions":[{"type":"multipleChoice","id":"dias","prompt":"Quais dias da semana?","options":[{"id":"a","label":"{{first}}"},{"id":"b","label":"{{second}}"}],"allowFreeText":true}]}""");

        var run = await ReplayTurnAsync(message, "pt-BR", [CreateHabit("Beber água"), CreateHabit("Caminhada")], refused ? [[card], [card]] : [[card]]);

        run.ToolResults.SelectMany(round => round).Select(result => result.Error).Should().Equal(refused ? ["request_is_complete"] : Array.Empty<string>());
        run.Issued.Should().ContainSingle();
    }

    [Fact]
    public async Task UnneededAsk_TwoHabitsWithTheSameTitleStayAQuestion()
    {
        Habit[] walks = [CreateHabit("Walk"), CreateHabit("Walk")];

        var run = await ReplayTurnAsync("walk only tuesday and thursday", "en", walks,
            [[RecordsAsk("Which walk?", walks[0].Id, walks[1].Id)]]);

        run.ToolResults.Should().BeEmpty();
        run.Issued.Should().ContainSingle();
    }

    [Theory]
    [InlineData("Help me")]
    [InlineData("move my Gym habit to a free evening of this week")]
    public async Task UnneededAsk_ARequestWithNoStatedScheduleIsIssued(string message)
    {
        var run = await ReplayTurnAsync(message, "en", [CreateHabit("Gym"), CreateHabit("Run")], [[PlainAsk()]]);

        run.ToolResults.Should().BeEmpty();
        run.Issued.Should().ContainSingle();
    }

    [Fact]
    public async Task UnneededAsk_ACheckInCardStays()
    {
        const string checkIn = """{"form":"choice","missing_input":"check_in","question":"How was it?","options":[{"id":"a","label":"Good"},{"id":"b","label":"Bad"}]}""";

        var run = await ReplayTurnAsync("walk twice a week", "en", [CreateHabit("Water")], [[PlainAsk(checkIn)]]);

        run.ToolResults.Should().BeEmpty();
        run.Issued.Should().ContainSingle();
    }

    [Fact]
    public async Task UnneededAsk_AQuestionAfterAQuestionOfTheAssistantStays()
    {
        var run = await ReplayTurnAsync("twice a week", "en", [CreateHabit("Water")], [[PlainAsk()]],
            [new("user", "Add a habit."), new("assistant", "Which habit do you want to add?")]);

        run.ToolResults.Should().BeEmpty();
        run.Issued.Should().ContainSingle();
    }
}
