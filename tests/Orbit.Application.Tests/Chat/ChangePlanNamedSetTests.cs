using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat.Models;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Application.Tests.Chat.Tools;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>
/// A request that names every item gets its preview with no question, and a shared move in the filter form of
/// <c>bulk_update_habits</c> writes every selected habit (thomasluizon/orbit-tickets#2815).
/// </summary>
public partial class ProcessUserChatCommandHandlerTests
{
    private const string NewHabitsCard = """{"form":"pickList","missing_input":"bulk_selection","title":"Quais atividades deseja criar diariamente?","action":"create_habits","items":[{"id":"alongar","label":"Alongar","arguments":"{\"title\":\"Alongar\"}"},{"id":"diario","label":"Escrever no diário","arguments":"{\"title\":\"Escrever no diário\"}"},{"id":"cha","label":"Tomar chá","arguments":"{\"title\":\"Tomar chá\"}"}]}""";
    private const string ReadingCard = """{"form":"pickList","missing_input":"bulk_selection","title":"Quais hábitos de leitura?","action":"create_habits","items":[{"id":"livros","label":"Leitura de livros","arguments":"{\"title\":\"Leitura de livros\"}"},{"id":"noticias","label":"Leitura de notícias","arguments":"{\"title\":\"Leitura de notícias\"}"}]}""";
    private const string UnlogCard = """{"form":"choice","missing_input":"bulk_selection","question":"Quer desfazer a conclusão de hoje de todos eles?","options":[{"id":"all","label":"Todos os 80"},{"id":"none","label":"Cancelar"}]}""";
    private const string TagCard = """{"form":"choice","missing_input":"bulk_selection","question":"Quer apagar todas elas?","options":[{"id":"all","label":"Apagar as 80"},{"id":"cancel","label":"Cancelar"}]}""";
    private const string MoveCard = """{"form":"choice","missing_input":"bulk_selection","question":"Should I move these 32 under Projects?","options":[{"id":"move_found","label":"Move these 32"},{"id":"cancel","label":"Cancel"}]}""";
    private const string GoalCard = """{"form":"pickList","missing_input":"bulk_selection","title":"Quais metas você quer criar?","action":"create_habits","items":[{"id":"meta-01","label":"Meta 01","arguments":"{\"title\":\"Meta 01\"}"},{"id":"meta-02","label":"Meta 02","arguments":"{\"title\":\"Meta 02\"}"}]}""";

    internal const string RenameCard = """{"form":"choice","missing_input":"bulk_selection","question":"O índice mostra apenas 33 dos 80 hábitos. Quer renomear somente esses 33 ou buscar o restante antes?","options":[{"id":"visible","label":"Renomear os 33","description":"Só os visíveis"},{"id":"fetch","label":"Buscar os 80","description":"Carregar os demais"}]}""";
    internal const string RenameRequest = "Renomeie meus 80 hábitos de \"Lote 01\" até \"Lote 80\" para \"Rodada 01\" até \"Rodada 80\", cada um com o seu número.";

    private const string CreateCard = """{"form":"choice","missing_input":"bulk_selection","question":"Quais hábitos de leitura devo criar?","options":[{"id":"all","label":"Todos os 80"},{"id":"first40","label":"Os primeiros 40"},{"id":"last40","label":"Os últimos 40"}]}""";

    /// <summary>The request of the create-habits case of the 80-record proof, which the model answered with <see cref="CreateCard"/>.</summary>
    internal static string CountedList(int names) =>
        $"Crie estes 80 hábitos diários, um para cada nome: {string.Join(", ", Enumerable.Range(1, names).Select(number => $"Leitura {number:00}"))}.";

    public static TheoryData<string> CountedLists => new()
    {
        CountedList(80),
        "Create these 3 daily habits: Read, Run, and Sleep early.",
        "Crie 3 metas, uma para cada um destes nomes: Ler, Correr, Dormir.",
        "Crie 3 etiquetas, uma para cada uma destas áreas: Casa, Saúde, Trabalho.",
        "Create 3 goals, one for each one of these names: Read, Run, Sleep.",
        "Crie 3 hábitos para mim:\nLer\nCorrer\nDormir cedo"
    };

    [Theory]
    [MemberData(nameof(CountedLists))]
    public async Task ChangePlanAsk_ACountedListOfNamesGetsTheWriteInPlaceOfAQuestion(string message)
    {
        var (issued, toolResults) = await RunBulkAskAsync(message, CreateCard);

        issued.Should().BeEmpty();
        toolResults.Should().ContainSingle().Which.Should().ContainSingle().Which.Error.Should().Be("items_already_named");
    }

    public static TheoryData<string> PartialLists => new()
    {
        CountedList(40),
        "Crie 2 destes 4 hábitos: Ler, Correr, Dormir cedo, Meditar.",
        "Delete some of these 3 habits: Read, Run, Sleep.",
        "Apague alguns destes 3 hábitos: Ler, Correr, Dormir.",
        "Archive a few of my 4 habits: Read, Run, Sleep, Walk.",
        "Tenho 3 hábitos: Ler, Correr, Dormir. Quero apagar alguns.",
        "Crie alguns hábitos de leitura às 20:30."
    };

    [Theory]
    [MemberData(nameof(PartialLists))]
    public async Task ChangePlanAsk_AListThatDoesNotMatchItsCountKeepsItsQuestion(string message)
    {
        var (issued, _) = await RunBulkAskAsync(message, CreateCard);

        issued.Should().ContainSingle();
    }

    private const string LogCard = """{"form":"pickList","missing_input":"bulk_selection","title":"Which habits did you do?","action":"log_habits","items":[{"id":"walk","label":"Walk","arguments":"{\"habit_id\":\"{walk}\",\"date\":\"2026-05-01\"}"},{"id":"read","label":"Read","arguments":"{\"habit_id\":\"{read}\",\"date\":\"2026-05-01\"}"}]}""";

    [Theory]
    [InlineData("Desfaça a conclusão de hoje dos meus 80 hábitos que começam com \"Lote\".", UnlogCard)]
    [InlineData("Apague as 80 etiquetas que começam com \"Etiqueta\".", TagCard)]
    [InlineData("Apague todas as etiquetas chamadas Etiqueta.", TagCard)]
    [InlineData("Move all 80 of my habits that start with \"Bulk\" under my habit \"Projects\".", MoveCard)]
    [InlineData("Crie 80 metas, uma para cada um destes nomes: Meta 01, Meta 02.", GoalCard)]
    [InlineData(RenameRequest, RenameCard)]
    [InlineData("alongar + diario + chá, diariamente", NewHabitsCard)]
    [InlineData("todo dia: alongamento .. diario .. chá", NewHabitsCard)]
    public async Task ChangePlanAsk_ARequestThatNamesEveryItemGetsTheWriteInPlaceOfAQuestion(string message, string card)
    {
        var (issued, toolResults) = await RunBulkAskAsync(message, card);

        issued.Should().BeEmpty();
        var failed = toolResults.Should().ContainSingle().Which.Should().ContainSingle().Subject;
        failed.Error.Should().Be("items_already_named");
        JsonSerializer.Serialize(failed.Payload).Should().Contain("Make the one write call for all of them now");
    }

    [Theory]
    [InlineData("Renomeie meus 5 hábitos de \"Lote 01\" até \"Lote 80\" para \"Rodada 01\" até \"Rodada 80\".", RenameCard)]
    [InlineData("Renomeie 2 dos meus 80 hábitos de \"Lote 01\" até \"Lote 80\" para o nome \"Rodada\".", RenameCard)]
    [InlineData("Renomeie o hábito \"Lote 01\" para \"Lote 80\".", RenameCard)]
    [InlineData("Desfaça a conclusão de hoje de alguns dos meus hábitos.", UnlogCard)]
    [InlineData("Apague 2 das minhas etiquetas que começam com \"Etiqueta\".", TagCard)]
    [InlineData("I have 7 tags called Old, delete two of them.", TagCard)]
    [InlineData("Delete my old tags every week.", TagCard)]
    [InlineData("Crie algumas metas para mim.", GoalCard)]
    [InlineData("quero hábitos de leitura diariamente", ReadingCard)]
    [InlineData("alongar e outras coisas boas, diariamente", NewHabitsCard)]
    [InlineData("Log all the habits I did today.", LogCard)]
    [InlineData("Delete 2 of my 80 tags that start with Old.", TagCard)]
    public async Task ChangePlanAsk_ARequestThatDoesNotSayWhichItemsKeepsItsQuestion(string message, string card)
    {
        var (issued, _) = await RunBulkAskAsync(message, card);

        issued.Should().ContainSingle();
    }

    [Theory]
    [InlineData("habit_ids")]
    [InlineData("search")]
    public async Task ChangePlanWrite_AFilterMoveWithOneParentWritesEverySelectedHabit(string select)
    {
        using var pipeline = new ChatToolPipeline();
        EnableChangePlan();
        SetupUserAndPayGate();
        var parent = CreateHabit("Projects");
        var children = new[] { CreateHabit("Bulk 01"), CreateHabit("Bulk 02"), CreateHabit("Bulk 03") };
        SetupSelectionHabits([parent, .. children]);
        pipeline.Habits.AddRange([parent, .. children]);
        object filter = select == "habit_ids"
            ? new { habit_ids = children.Select(habit => habit.Id) }
            : new { search = "Bulk" };
        SetupAiResponse(new AiResponse
        {
            ConversationContext = TestConversationContext,
            ToolCalls = [new("bulk_update_habits", "move", JsonSerializer.SerializeToElement(
                new { filter, updates = (object?)null, parent_habit_id = parent.Id, request_actions = new[] { "edit" } }))]
        });
        _aiIntentService.ContinueWithToolResultsAsync(Arg.Any<AiConversationContext>(), Arg.Any<IReadOnlyList<AiToolCallResult>>(),
                Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new AiResponse { TextMessage = "Ready." }));

        var result = await CreateHandler(new BulkUpdateHabitsTool(pipeline.Mediator)).Handle(new(UserId, "Move them under Projects"), default);

        result.IsSuccess.Should().BeTrue(result.Error);
        children.Select(habit => habit.ParentHabitId).Should().Equal(parent.Id, parent.Id, parent.Id);
        parent.ParentHabitId.Should().BeNull();
    }

    [Theory]
    [InlineData("Move all 3 of my habits that start with \"Bulk\" under my habit \"Projects\".", true)]
    [InlineData("Mova meus 3 hábitos que começam com \"Bulk\" para dentro de \"Projects\".", true)]
    [InlineData("Move 2 of my habits that start with \"Bulk\" under my habit \"Projects\".", false)]
    [InlineData("Of my 3 habits that start with \"Bulk\", move the first 2 under \"Projects\".", false)]
    public async Task ChangePlanWrite_AChangeThatLeavesOutACountedHabitIsRefusedOnce(string message, bool refused)
    {
        using var pipeline = new ChatToolPipeline();
        EnableChangePlan();
        SetupUserAndPayGate();
        var parent = CreateHabit("Projects");
        var children = new[] { CreateHabit("Bulk 01"), CreateHabit("Bulk 02"), CreateHabit("Bulk 03") };
        SetupSelectionHabits([parent, CreateHabit("Bulky shopping"), .. children]);
        pipeline.Habits.AddRange([parent, .. children]);
        AiToolCall Move(string id, IEnumerable<Habit> habits) => new("bulk_update_habits", id, JsonSerializer.SerializeToElement(
            new { filter = new { habit_ids = habits.Select(habit => habit.Id) }, parent_habit_id = parent.Id }));
        SetupAiResponse(new AiResponse { ConversationContext = TestConversationContext, ToolCalls = [Move("some", children.Take(2))] });
        var toolResults = new List<AiToolCallResult>();
        _aiIntentService.ContinueWithToolResultsAsync(Arg.Any<AiConversationContext>(),
                Arg.Do<IReadOnlyList<AiToolCallResult>>(results => toolResults.AddRange(results)),
                Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(refused
                    ? new AiResponse { ConversationContext = TestConversationContext, ToolCalls = [Move("every", children)] }
                    : new AiResponse { TextMessage = "Ready." }),
                Result.Success(new AiResponse { TextMessage = "Ready." }));

        var result = await CreateHandler(new BulkUpdateHabitsTool(pipeline.Mediator)).Handle(new(UserId, message,
            ClientContext: new(SupportsParts: true, PartKinds: ["choice", "question", "pickList"])), default);

        result.IsSuccess.Should().BeTrue(result.Error);
        var payloads = JsonSerializer.Serialize(toolResults.Select(item => item.Payload));
        payloads.Contains("records_missing", StringComparison.Ordinal).Should().Be(refused);
        payloads.Contains(children[2].Id.ToString(), StringComparison.Ordinal).Should().Be(refused);
        children.Select(habit => habit.ParentHabitId).Should().Equal(parent.Id, parent.Id, refused ? parent.Id : null);
    }

    [Theory]
    [InlineData("Move my Walk habit under Projects.", "Walk", "ask_needed", "Walk", "Walk")]
    [InlineData("Move my Walk habit under Projects.", "Walk", "ask_needed", "Walk", "Projects")]
    [InlineData("Move all 2 of my habits that start with \"Bulk\" under my habit \"Projects\".", "Bulk 01", "records_missing", "Bulk 01", "Bulk 02")]
    public async Task ChangePlanWrite_ASearchMoveWithOneParentKeepsTheGuardsOfItsRecords(
        string message, string search, string error, string first, string second)
    {
        using var pipeline = new ChatToolPipeline();
        EnableChangePlan();
        SetupUserAndPayGate();
        var parent = CreateHabit("Projects");
        var habits = new[] { parent, CreateHabit(first), CreateHabit(second) };
        SetupSelectionHabits(habits);
        pipeline.Habits.AddRange(habits);
        SetupAiResponse(new AiResponse
        {
            ConversationContext = TestConversationContext,
            ToolCalls = [new("bulk_update_habits", "move", JsonSerializer.SerializeToElement(
                new { filter = new { search }, parent_habit_id = parent.Id }))]
        });
        var toolResults = new List<AiToolCallResult>();
        _aiIntentService.ContinueWithToolResultsAsync(Arg.Any<AiConversationContext>(),
                Arg.Do<IReadOnlyList<AiToolCallResult>>(results => toolResults.AddRange(results)),
                Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new AiResponse { TextMessage = "Ready." }));

        var result = await CreateHandler(new BulkUpdateHabitsTool(pipeline.Mediator)).Handle(new(UserId, message,
            ClientContext: new(SupportsParts: true, PartKinds: ["choice", "question", "pickList"])), default);

        result.IsSuccess.Should().BeTrue(result.Error);
        JsonSerializer.Serialize(toolResults.Select(item => item.Payload)).Should().Contain(error);
        habits.Should().OnlyContain(habit => habit.ParentHabitId == null);
    }

    [Fact]
    public async Task BulkUpdate_AParentBesideAFilterOutsideTheChatIsRefusedAndNeverDropped()
    {
        using var pipeline = new ChatToolPipeline();
        var habit = CreateHabit("Bulk 01");
        pipeline.Habits.Add(habit);

        var result = await new BulkUpdateHabitsTool(pipeline.Mediator).ExecuteAsync(JsonSerializer.SerializeToElement(
            new { filter = new { all = true }, updates = new { emoji = "🔥" }, parent_habit_id = Guid.NewGuid() }), UserId, default);

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("items");
        habit.Emoji.Should().BeNull();
        habit.ParentHabitId.Should().BeNull();
    }

    private async Task<(List<IssuedAiBlock> Issued, List<IReadOnlyList<AiToolCallResult>> ToolResults)> RunBulkAskAsync(
        string message, string card)
    {
        EnableChangePlan();
        SetupUserAndPayGate();
        var issued = new List<IssuedAiBlock>();
        _blockStore.AddAsync(Arg.Do<IssuedAiBlock>(issued.Add), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        var toolResults = new List<IReadOnlyList<AiToolCallResult>>();
        _aiIntentService.ContinueWithToolResultsAsync(Arg.Any<AiConversationContext>(),
                Arg.Do<IReadOnlyList<AiToolCallResult>>(results => toolResults.Add([.. results])),
                Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new AiResponse { TextMessage = "Ready." }));

        using var pipeline = new ChatToolPipeline();
        var planner = new BulkHabitReplayPlanner(Substitute.For<IIdempotencyContext>(), Substitute.For<IIdempotencyStore>(), pipeline.UnitOfWork);
        var owned = new[] { CreateHabit("Walk"), CreateHabit("Read") };
        SetupSelectionHabits(owned);
        pipeline.Habits.AddRange(owned);
        card = card.Replace("{walk}", owned[0].Id.ToString()).Replace("{read}", owned[1].Id.ToString());
        var ask = new AskTool(new BulkCreateHabitsTool(HabitCommands),
            new BulkLogHabitsTool(pipeline.Mediator, pipeline.HabitRepository, pipeline.UserDates, planner),
            new BulkSkipHabitsTool(pipeline.Mediator, pipeline.HabitRepository, pipeline.UserDates, planner), _userDateService);

        SetupAiResponse(new AiResponse
        {
            ConversationContext = TestConversationContext,
            ToolCalls = [new("ask", "ask", ParseArguments(card))]
        });

        var result = await CreateHandler(ask).Handle(new(UserId, message,
            ClientContext: new(SupportsParts: true, PartKinds: ["choice", "question", "pickList"])), default);

        result.IsSuccess.Should().BeTrue(result.Error);
        return (issued, toolResults);
    }
}
