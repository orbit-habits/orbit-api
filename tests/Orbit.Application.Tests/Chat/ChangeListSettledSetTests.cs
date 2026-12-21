using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Domain.Entities;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>
/// A request that already tells which habits, how often or which habit it means gets the change or the count with no question
/// (thomasluizon/orbit-tickets#2225).
/// </summary>
public partial class ProcessUserChatCommandHandlerTests
{
    private static Habit[] WaterFamily()
    {
        var parent = CreateHabit("Water");
        Habit[] children = [.. Enumerable.Range(0, 6).Select(_ => CreateHabit("Water - 710ml"))];
        foreach (var child in children)
            child.SetParentHabitId(parent.Id);
        return [parent, .. children];
    }

    private static object[] Ids(IEnumerable<Habit> habits) => [.. habits.Select(habit => (object)habit.Id)];

    public static TheoryData<string, string> WholeSetRequests => new()
    {
        { "en", "Rename all the Water - 710ml habits to Water - 1.18L" },
        { "en", "change every Water - 710ml to Water - 1.18L" },
        { "en", "All my Water - 710ml habits should be called Water - 1.18L" },
        { "pt-BR", "Renomeia todos os Water - 710ml pra Water - 1.18L" },
        { "pt-BR", "muda todo Water - 710ml pra Water - 1.18L" },
        { "pt-BR", "quero que todos os meus Water - 710ml se chamem Water - 1.18L" },
        { "en", "I have 8 Water - 710ml habits, rename all of them to Water - 1.18L" },
        { "en", "rename my 8 Water - 710ml habits to Water - 1.18L" },
        { "en", "There are 8 Water - 710ml in my list, change them all to Water - 1.18L" },
        { "pt-BR", "Tenho 8 hábitos Water - 710ml, renomeia todos pra Water - 1.18L" },
        { "pt-BR", "renomeia meus 8 Water - 710ml pra Water - 1.18L" },
        { "pt-BR", "Tem 8 Water - 710ml na minha lista, muda todos pra Water - 1.18L" },
        { "en", "Delete all my Water - 710ml habits" },
        { "en", "remove every Water - 710ml habit" },
        { "en", "I do not want any of the Water - 710ml habits, delete them" },
        { "en", "I don't need any Water - 710ml habits, delete them" },
        { "pt-BR", "Apaga todos os meus hábitos Water - 710ml" },
        { "pt-BR", "exclui todo hábito Water - 710ml" },
        { "pt-BR", "Não quero mais nenhum hábito Water - 710ml, apaga eles" }
    };

    [Theory]
    [MemberData(nameof(WholeSetRequests))]
    public async Task SettledSet_AQuestionAboutAWholeSetIsRefusedOnceWithEachOfItsHabits(string language, string message)
    {
        var family = WaterFamily();
        var ask = RecordsAsk("Which Water - 710ml habits?", Ids(family[1..]));

        var run = await ReplayTurnAsync(message, language, family, [[ask], [ask]]);

        var payload = RefusalOf(run, "record_already_named");
        payload.Should().ContainAll(family[1..].Select(habit => habit.Id.ToString())).And.NotContain(family[0].Id.ToString());
        run.Issued.Should().ContainSingle();
    }

    [Theory]
    [MemberData(nameof(WholeSetRequests))]
    public async Task SettledSet_AChangeOfAWholeSetNeedsNoQuestion(string language, string message)
    {
        var family = WaterFamily();
        var delete = new AiToolCall("bulk_delete_habits", "delete",
            JsonSerializer.SerializeToElement(new { habit_ids = family[1..].Select(habit => habit.Id) }));

        var run = await ReplayTurnAsync(message, language, family, [[delete]]);

        ListErrors(run).Should().NotContain(error => error.Code == "ask_needed");
    }

    [Theory]
    [InlineData("en", "Delete the last 2 Water - 710ml habits", 4, 5)]
    [InlineData("en", "remove the last two Water - 710ml", 4, 5)]
    [InlineData("en", "Get rid of the 2 Water - 710ml at the end of the list", 4, 5)]
    [InlineData("pt-BR", "Apaga os 2 últimos Water - 710ml", 4, 5)]
    [InlineData("pt-BR", "exclui os dois últimos hábitos Water - 710ml", 4, 5)]
    [InlineData("pt-BR", "tira os 2 Water - 710ml do fim da lista", 4, 5)]
    [InlineData("en", "delete the first two Water - 710ml", 0, 1)]
    [InlineData("pt-BR", "apaga os 2 Water - 710ml do topo da lista", 0, 1)]
    public async Task SettledSet_AQuestionAboutACountedEndIsRefusedWithTheHabitsAtThatEnd(string language, string message, int first, int second)
    {
        var family = WaterFamily();

        var run = await ReplayTurnAsync(message, language, family, [[RecordsAsk("Which two?", Ids(family[1..]))]]);

        var payload = RefusalOf(run, "record_already_named");
        family[1..].Where(habit => payload.Contains(habit.Id.ToString(), StringComparison.Ordinal))
            .Should().Equal(family[1 + first], family[1 + second]);
    }

    [Theory]
    [InlineData("rename my Water - 710ml habit to Water - 1.18L")]
    [InlineData("delete 2 of my Water - 710ml habits")]
    [InlineData("delete all 3 Water - 710ml")]
    [InlineData("delete two Water - 710ml and rename all the others to Water - 1.18L")]
    [InlineData("I have 8 Water - 710ml habits, rename the third to Water - 1.18L")]
    [InlineData("quero beber Water - 710ml o dia todo, muda o nome dele")]
    [InlineData("delete all my Water - 710ml habits except the first")]
    public async Task SettledSet_ARequestThatLeavesTheHabitsOpenKeepsItsQuestion(string message)
    {
        var family = WaterFamily();

        var run = await ReplayTurnAsync(message, "en", family, [[RecordsAsk("Which one?", Ids(family[1..]))]]);

        CardRecords(run.Issued.Should().ContainSingle().Subject).Should().BeEquivalentTo(family[1..].Select(habit => habit.Id.ToString()));
    }

    [Theory]
    [InlineData("en", "I have 7 habits called Water, delete two of them and rename the other 4 to Water - 1.18L")]
    [InlineData("en", "Water shows up 7 times: delete two, and the other four become Water - 1.18L")]
    [InlineData("pt-BR", "dos meus 7 hábitos Water, exclui 2 e renomeia os outros 4 pra Water - 1.18L")]
    public async Task SettledSet_ACardAboutCountedChildrenLeavesTheirParentOut(string language, string message)
    {
        var family = WaterFamily();

        var run = await ReplayTurnAsync(message, language, family, [[RecordsAsk("Which two should I delete?", Ids(family))]]);

        CardRecords(run.Issued.Should().ContainSingle().Subject).Should().BeEquivalentTo(family[1..].Select(habit => habit.Id.ToString()));
    }

    [Theory]
    [InlineData("en", "I have 7 habits called Water, delete two of them and rename the other 4 to Water - 1.18L",
        "Which six Water records should be changed, with two deleted and the other four renamed?", "Which “Water - 710ml” habits should I delete?")]
    [InlineData("pt-BR", "dos meus 7 hábitos Water, exclui 2 e renomeia os outros 4 pra Water - 1.18L",
        "Há 7 hábitos relacionados à água, mas você especificou 6 ações. Qual deve ficar sem alteração?", "Quais hábitos “Water - 710ml” devo excluir?")]
    [InlineData("en", "I have 7 habits called Water, delete two of them and rename the other 4 to Water - 1.18L",
        "Which four should I rename?", "Which four should I rename?")]
    [InlineData("en", "never delete Water - 710ml, rename 2 of them to Water - 1.18L", "Which ones?", "Which ones?")]
    [InlineData("en", "delete Read and rename 2 of my Water - 710ml to Water - 1.18L", "Which ones?", "Which ones?")]
    public async Task SettledSet_ACardAboutACountedDeleteAsksWhichOnesToDelete(string language, string message, string asked, string shown)
    {
        Habit[] habits = [.. WaterFamily(), CreateHabit("Read")];

        var run = await ReplayTurnAsync(message, language, habits, [[RecordsAsk(asked, Ids(habits[1..7]))]]);

        var card = run.Issued.Should().ContainSingle().Subject.ReadDefinition();
        (card.Questions is [var question, ..] ? question.Prompt : card.Title).Should().Be(shown);
    }

    [Fact]
    public async Task SettledSet_ACardWithNoCountedChildIsRefused()
    {
        var family = WaterFamily();
        var card = PlainAsk("""{"form":"choice","missing_input":"record_selection","question":"O hábito Water ou os sub-hábitos?","options":[{"id":"parent","label":"Hábito Water"},{"id":"children","label":"Sub-hábitos 710ml"}],"allowFreeText":true}""");

        var run = await ReplayTurnAsync("Tenho 7 hábitos chamados Water, apaga dois e renomeia os outros 4 pra Water - 1.18L", "pt-BR", family,
            [[card], [RecordsAsk("Quais 2 apagar?", Ids(family[1..]))]]);

        RefusalOf(run, "ask_names_no_record");
        CardRecords(run.Issued.Should().ContainSingle().Subject).Should().BeEquivalentTo(family[1..].Select(habit => habit.Id.ToString()));
    }

    [Theory]
    [InlineData("record_selection")]
    [InlineData("bulk_selection")]
    public async Task SettledSet_ACardWithEachNamedHabitIsRefusedForEachSelectionInput(string input)
    {
        Habit[] habits = [CreateHabit("Water"), CreateHabit("Walk"), CreateHabit("Read")];
        var card = PlainAsk($$"""{"form":"choice","missing_input":"{{input}}","question":"Which habits should I wipe?","about":["{{habits[0].Id}}","{{habits[1].Id}}"],"several":true,"allowFreeText":false}""");

        var run = await ReplayTurnAsync("wipe water + walk", "en", habits, [[card]]);

        RefusalOf(run, "record_already_named").Should().ContainAll(habits[..2].Select(habit => habit.Id.ToString()));
    }

    [Theory]
    [InlineData("tira o Beber água e a Caminhada também", "Beber água", "Caminhada", true)]
    [InlineData("exclui Beber água ou Caminhada, tanto faz", "Beber água", "Caminhada", false)]
    [InlineData("exclui Regar plantas da sala", "Regar plantas", "Regar plantas da sala", false)]
    public async Task SettledSet_ACardForOneHabitIsRefusedWhenTheMessageTakesEachOfferedHabit(string message, string first, string second, bool refused)
    {
        Habit[] habits = [CreateHabit(first), CreateHabit(second), CreateHabit("Ler")];
        var card = PlainAsk($$"""{"form":"choice","missing_input":"record_selection","question":"Qual dos hábitos você quer excluir?","about":["{{habits[0].Id}}","{{habits[1].Id}}"],"several":false,"allowFreeText":false}""");

        var run = await ReplayTurnAsync(message, "pt-BR", habits, [[card]]);

        run.ToolResults.SelectMany(round => round).Count(result => result.Error == "record_already_named").Should().Be(refused ? 1 : 0);
        if (refused) RefusalOf(run, "record_already_named").Should().ContainAll(habits[..2].Select(habit => habit.Id.ToString()));
    }

    [Theory]
    [InlineData("""{"habit_ids":IDS,"filter":{"all":true,"habit_ids":null,"tag":null,"is_completed":false}}""", true)]
    [InlineData("""{"habit_ids":null,"filter":{"all":true,"habit_ids":IDS}}""", true)]
    [InlineData("""{"habit_ids":IDS,"filter":{"all":true,"search":"water"}}""", false)]
    public async Task SettledSet_ADeleteWithIdsAndEveryHabitTakesTheIds(string arguments, bool narrowed)
    {
        Habit[] habits = [CreateHabit("Water"), CreateHabit("Walk"), CreateHabit("Read")];
        var ids = JsonSerializer.Serialize(habits[..2].Select(habit => habit.Id));

        var run = await ReplayTurnAsync("wipe water + walk", "en", habits,
            [[new("bulk_delete_habits", "delete", ParseArguments(arguments.Replace("IDS", ids, StringComparison.Ordinal)))]]);

        HeldRecordIds(run).Should().BeEquivalentTo(habits[..2].Select(habit => habit.Id.ToString()));
        run.Held.Should().ContainSingle().Which.Arguments.GetRawText().Contains("\"all\":true", StringComparison.Ordinal).Should().Be(!narrowed);
    }

    [Theory]
    [InlineData("pt-BR", "vitaminas de manha, diario", true)]
    [InlineData("en", "vitamins in the morning, daily", true)]
    [InlineData("pt-BR", "vitaminas, corrida, diario", false)]
    [InlineData("pt-BR", "vitaminas de manha e diario de noite", false)]
    public async Task SettledSet_AClosingDailyWordMakesNoSecondHabit(string language, string message, bool refused)
    {
        var create = new BulkCreateHabitsTool(_mediator);
        AiResponse Twice() => ChangeList(null, true, ("create", create.Name, new
        {
            request_actions = new[] { "create" },
            habits = new[]
            {
                new { title = "Tomar vitaminas", frequency_unit = "Day", frequency_quantity = 1 },
                new { title = "Escrever no diário", frequency_unit = "Day", frequency_quantity = 1 }
            }
        }));

        var run = await RunChangeListAsync(language, _ => Twice(), _ => [Twice(), Text(language)], message: message, tools: [create]);

        var errors = run.ToolResults.Select(round => round.Where(result => !result.Success).SelectMany(ErrorsOf)
            .Count(error => error.Code == "daily_word_is_schedule")).ToArray();
        errors.Sum().Should().Be(refused ? 1 : 0);
    }

    [Theory]
    [InlineData("How was Water in the last 7 days?", "last_7_days", true)]
    [InlineData("How was Water in the last 7 days?", "today", false)]
    [InlineData("How were Water and Walk in the last 7 days?", "last_7_days", false)]
    [InlineData("How was my week?", "last_7_days", false)]
    public async Task SettledSet_ASummaryOfSeveralDaysForOneHabitPointsToItsMetrics(string message, string period, bool refused)
    {
        Habit[] habits = [CreateHabit("Water"), CreateHabit("Walk")];
        var read = new AiToolCall("get_daily_summary", "read", JsonSerializer.SerializeToElement(new { relative_period = period }));

        var run = await ReplayTurnAsync(message, "en", habits, [[read], [read]], reads: [new GetDailySummaryTool(_mediator, _userDateService)]);

        var refusals = run.ToolResults.SelectMany(round => round).Where(result => result.Error == "summary_has_no_habit_count").ToArray();
        refusals.Should().HaveCount(refused ? 1 : 0);
        if (refused) JsonSerializer.Serialize(refusals[0].Payload).Should().Contain(habits[0].Id.ToString()).And.Contain("get_habit_metrics");
    }

    [Theory]
    [InlineData("How many times did I complete Water in the last 7 days?", "Water", "last_7_days", true)]
    [InlineData("how many days did I do Water over the past 7 days", "Water", "last_7_days", true)]
    [InlineData("Count my Water completions for the last seven days", "Water", "last_7_days", true)]
    [InlineData("Quantas vezes eu concluí Beber água nos últimos 7 dias?", "Beber água", "last_7_days", true)]
    [InlineData("quantos dias eu fiz o Beber água nos últimos 7 dias", "Beber água", "last_7_days", true)]
    [InlineData("Conta quantas vezes completei Beber água nos últimos sete dias", "Beber água", "last_7_days", true)]
    [InlineData("How many times did I complete Water today?", "Water", "today", false)]
    [InlineData("How many times did I do Water and Walk in the last 7 days?", "Water", "last_7_days", false)]
    [InlineData("How many times did I complete my habits in the last 7 days?", "Water", "last_7_days", false)]
    [InlineData("me conta como foi o Beber água na semana", "Beber água", "last_7_days", false)]
    public async Task SettledSet_ACountOfOneHabitReadsItsMetricsInPlaceOfTheSummary(string message, string title, string period, bool counted)
    {
        Habit[] habits = [CreateHabit(title), CreateHabit("Walk")];
        var read = new AiToolCall("get_daily_summary", "read", JsonSerializer.SerializeToElement(new { relative_period = period, generate_narrative = false, language = "en" }));

        var run = await ReplayTurnAsync(message, "en", habits, [[read]],
            reads: [new GetDailySummaryTool(_mediator, _userDateService), new GetHabitMetricsTool(_mediator)]);

        run.ToolResults.SelectMany(round => round).Should().ContainSingle(result => result.Id == "read")
            .Which.Name.Should().Be(counted ? "get_habit_metrics" : "get_daily_summary");
        if (!counted) return;
        var arguments = run.Held.Should().ContainSingle().Subject.Arguments;
        arguments.GetProperty("habit_id").GetString().Should().Be(habits[0].Id.ToString());
        arguments.GetProperty("relative_period").GetString().Should().Be(period);
        arguments.TryGetProperty("generate_narrative", out _).Should().BeFalse();
    }
}
