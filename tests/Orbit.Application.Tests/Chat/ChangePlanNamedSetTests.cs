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
    private const string UnlogCard = """{"form":"choice","missing_input":"bulk_selection","question":"Quer desfazer a conclusão de hoje de todos eles?","options":[{"id":"all","label":"Todos os 80"},{"id":"none","label":"Cancelar"}]}""";
    private const string TagCard = """{"form":"choice","missing_input":"bulk_selection","question":"Quer apagar todas elas?","options":[{"id":"all","label":"Apagar as 80"},{"id":"cancel","label":"Cancelar"}]}""";
    private const string MoveCard = """{"form":"choice","missing_input":"bulk_selection","question":"Should I move these 32 under Projects?","options":[{"id":"move_found","label":"Move these 32"},{"id":"cancel","label":"Cancel"}]}""";
    private const string GoalCard = """{"form":"pickList","missing_input":"bulk_selection","title":"Quais metas você quer criar?","action":"create_habits","items":[{"id":"meta-01","label":"Meta 01","arguments":"{\"title\":\"Meta 01\"}"},{"id":"meta-02","label":"Meta 02","arguments":"{\"title\":\"Meta 02\"}"}]}""";

    private const string RenameCard = """{"form":"choice","missing_input":"bulk_selection","question":"O índice mostra apenas 33 dos 80 hábitos. Quer renomear somente esses 33 ou buscar o restante antes?","options":[{"id":"visible","label":"Renomear os 33","description":"Só os visíveis"},{"id":"fetch","label":"Buscar os 80","description":"Carregar os demais"}]}""";
    private const string RenameAgainCard = """{"form":"choice","missing_input":"bulk_selection","question":"O índice mostra 33 de 80. Renomeio esses 33 ou busco os demais?","options":[{"id":"visible","label":"Renomear 33","description":"Só os visíveis"},{"id":"fetch","label":"Buscar os 80","description":"Carregar os demais"}]}""";
    private const string RenameRequest = "Renomeie meus 80 hábitos de \"Lote 01\" até \"Lote 80\" para \"Rodada 01\" até \"Rodada 80\", cada um com o seu número.";

    private const string LogCard = """{"form":"pickList","missing_input":"bulk_selection","title":"Which habits did you do?","action":"log_habits","items":[{"id":"walk","label":"Walk","arguments":"{\"habit_id\":\"{walk}\",\"date\":\"2026-05-01\"}"},{"id":"read","label":"Read","arguments":"{\"habit_id\":\"{read}\",\"date\":\"2026-05-01\"}"}]}""";

    [Theory]
    [InlineData("Desfaça a conclusão de hoje dos meus 80 hábitos que começam com \"Lote\".", UnlogCard)]
    [InlineData("Apague as 80 etiquetas que começam com \"Etiqueta\".", TagCard)]
    [InlineData("Apague todas as etiquetas chamadas Etiqueta.", TagCard)]
    [InlineData("Move all 80 of my habits that start with \"Bulk\" under my habit \"Projects\".", MoveCard)]
    [InlineData("Crie 80 metas, uma para cada um destes nomes: Meta 01, Meta 02.", GoalCard)]
    [InlineData(RenameRequest, RenameCard)]
    public async Task ChangePlanAsk_ARequestThatNamesEveryItemGetsTheWriteInPlaceOfAQuestion(string message, string card)
    {
        var (issued, toolResults) = await RunBulkAskAsync(message, card);

        issued.Should().BeEmpty();
        var failed = toolResults.Should().ContainSingle().Which.Should().ContainSingle().Subject;
        failed.Error.Should().Be("items_already_named");
        JsonSerializer.Serialize(failed.Payload).Should().Contain("Make the one write call for all of them now");
    }

    [Fact]
    public async Task ChangePlanAsk_ARefusedQuestionAboutTheNamedSetIsRefusedAgainOnTheSecondAsk()
    {
        var (issued, toolResults) = await RunBulkAskAsync(RenameRequest, RenameCard, RenameAgainCard);

        issued.Should().BeEmpty();
        toolResults.SelectMany(round => round).Select(item => item.Error).Should().Equal("items_already_named", "items_already_named");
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

    [Theory]
    [InlineData("items")]
    [InlineData("single")]
    public async Task ChangePlanWrite_ADeleteOfTagsByNameTellsTheModelToReadTheIdsWithTheLookupTool(string shape)
    {
        using var pipeline = new ChatToolPipeline();
        EnableChangePlan();
        SetupUserAndPayGate();
        object arguments = shape == "items"
            ? new { items = Enumerable.Range(1, 80).Select(number => new { tag_id = $"Etiqueta {number:00}" }) }
            : new { tag_id = "Etiqueta 01" };
        SetupAiResponse(new AiResponse
        {
            ConversationContext = TestConversationContext,
            ToolCalls = [new("delete_tag", "tags", JsonSerializer.SerializeToElement(arguments))]
        });
        var toolResults = new List<AiToolCallResult>();
        _aiIntentService.ContinueWithToolResultsAsync(Arg.Any<AiConversationContext>(),
                Arg.Do<IReadOnlyList<AiToolCallResult>>(results => toolResults.AddRange(results)),
                Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new AiResponse { TextMessage = "Ready." }));

        var result = await CreateHandler(new DeleteTagTool(pipeline.Mediator)).Handle(new(UserId,
            "Apague as 80 etiquetas que começam com \"Etiqueta\".",
            ClientContext: new(SupportsParts: true, PartKinds: ["choice", "question", "pickList"])), default);

        result.IsSuccess.Should().BeTrue(result.Error);
        var payload = JsonSerializer.Serialize(toolResults.Select(item => item.Payload));
        payload.Should().Contain("invalid_arguments").And.Contain("list_tags");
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
        string message, string card, string? secondCard = null)
    {
        EnableChangePlan();
        SetupUserAndPayGate();
        var issued = new List<IssuedAiBlock>();
        _blockStore.AddAsync(Arg.Do<IssuedAiBlock>(issued.Add), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        var toolResults = new List<IReadOnlyList<AiToolCallResult>>();
        _aiIntentService.ContinueWithToolResultsAsync(Arg.Any<AiConversationContext>(),
                Arg.Do<IReadOnlyList<AiToolCallResult>>(results => toolResults.Add([.. results])),
                Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(secondCard is null
                    ? new AiResponse { TextMessage = "Ready." }
                    : new AiResponse { ConversationContext = TestConversationContext, ToolCalls = [new("ask", "again", ParseArguments(secondCard))] }),
                Result.Success(new AiResponse { TextMessage = "Ready." }));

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
