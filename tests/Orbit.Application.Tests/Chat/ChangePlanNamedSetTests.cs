using System.Text.Json;
using FluentAssertions;
using MediatR;
using NSubstitute;
using Orbit.Application.Chat.Models;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Habits.Commands;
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

    [Theory]
    [InlineData("Desfaça a conclusão de hoje dos meus 80 hábitos que começam com \"Lote\".", UnlogCard)]
    [InlineData("Apague as 80 etiquetas que começam com \"Etiqueta\".", TagCard)]
    [InlineData("Apague todas as etiquetas chamadas Etiqueta.", TagCard)]
    [InlineData("Move all 80 of my habits that start with \"Bulk\" under my habit \"Projects\".", MoveCard)]
    [InlineData("Crie 80 metas, uma para cada um destes nomes: Meta 01, Meta 02.", GoalCard)]
    public async Task ChangePlanAsk_ARequestThatNamesEveryItemGetsTheWriteInPlaceOfAQuestion(string message, string card)
    {
        var (issued, toolResults) = await RunBulkAskAsync(message, card);

        issued.Should().BeEmpty();
        var failed = toolResults.Should().ContainSingle().Which.Should().ContainSingle().Subject;
        failed.Error.Should().Be("items_already_named");
        JsonSerializer.Serialize(failed.Payload).Should().Contain("Make the one write call for all of them now");
    }

    [Theory]
    [InlineData("Desfaça a conclusão de hoje de alguns dos meus hábitos.", UnlogCard)]
    [InlineData("Apague 2 das minhas etiquetas que começam com \"Etiqueta\".", TagCard)]
    [InlineData("I have 7 tags called Old, delete two of them.", TagCard)]
    [InlineData("Delete my old tags every week.", TagCard)]
    [InlineData("Crie algumas metas para mim.", GoalCard)]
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
        EnableChangePlan();
        SetupUserAndPayGate();
        var parent = CreateHabit("Projects");
        var children = new[] { CreateHabit("Bulk 01"), CreateHabit("Bulk 02"), CreateHabit("Bulk 03") };
        SetupSelectionHabits([parent, .. children]);
        _mediator.Send(Arg.Any<BulkUpdateHabitsCommand>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new BulkHabitMutationResult(3, 3, 0, false)));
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

        var result = await CreateHandler(new BulkUpdateHabitsTool(_mediator)).Handle(new(UserId, "Move them under Projects"), default);

        result.IsSuccess.Should().BeTrue(result.Error);
        var command = _mediator.ReceivedCalls().Select(call => call.GetArguments()[0]).OfType<BulkUpdateHabitsCommand>()
            .Should().ContainSingle().Subject;
        command.Items!.Select(item => item.HabitId).Should().BeEquivalentTo(children.Select(habit => habit.Id));
        command.Items!.Select(item => item.ParentHabitId).Should().AllBeEquivalentTo(parent.Id);
    }

    [Theory]
    [InlineData("Move all 3 of my habits that start with \"Bulk\" under my habit \"Projects\".", true)]
    [InlineData("Mova meus 3 hábitos que começam com \"Bulk\" para dentro de \"Projects\".", true)]
    [InlineData("Move 2 of my habits that start with \"Bulk\" under my habit \"Projects\".", false)]
    [InlineData("Of my 3 habits that start with \"Bulk\", move the first 2 under \"Projects\".", false)]
    public async Task ChangePlanWrite_AChangeThatLeavesOutACountedHabitIsRefusedOnce(string message, bool refused)
    {
        EnableChangePlan();
        SetupUserAndPayGate();
        var parent = CreateHabit("Projects");
        var children = new[] { CreateHabit("Bulk 01"), CreateHabit("Bulk 02"), CreateHabit("Bulk 03") };
        SetupSelectionHabits([parent, CreateHabit("Bulky shopping"), .. children]);
        _mediator.Send(Arg.Any<BulkUpdateHabitsCommand>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new BulkHabitMutationResult(3, 3, 0, false)));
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

        var result = await CreateHandler(new BulkUpdateHabitsTool(_mediator)).Handle(new(UserId, message,
            ClientContext: new(SupportsParts: true, PartKinds: ["choice", "question", "pickList"])), default);

        result.IsSuccess.Should().BeTrue(result.Error);
        var payloads = JsonSerializer.Serialize(toolResults.Select(item => item.Payload));
        payloads.Contains("records_missing", StringComparison.Ordinal).Should().Be(refused);
        payloads.Contains(children[2].Id.ToString(), StringComparison.Ordinal).Should().Be(refused);
        var command = _mediator.ReceivedCalls().Select(call => call.GetArguments()[0]).OfType<BulkUpdateHabitsCommand>()
            .Should().ContainSingle().Subject;
        command.Items!.Select(item => item.HabitId).Should().BeEquivalentTo(children.Take(refused ? 3 : 2).Select(habit => habit.Id));
    }

    [Fact]
    public async Task BulkUpdate_AParentBesideAFilterOutsideTheChatIsRefusedAndNeverDropped()
    {
        var result = await new BulkUpdateHabitsTool(_mediator).ExecuteAsync(JsonSerializer.SerializeToElement(
            new { filter = new { all = true }, updates = new { emoji = "🔥" }, parent_habit_id = Guid.NewGuid() }), UserId, default);

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("items");
        _mediator.ReceivedCalls().Should().BeEmpty();
    }

    private async Task<(List<IssuedAiBlock> Issued, List<IReadOnlyList<AiToolCallResult>> ToolResults)> RunBulkAskAsync(
        string message, string card)
    {
        EnableChangePlan();
        SetupUserAndPayGate();
        var issued = new List<IssuedAiBlock>();
        _blockStore.AddAsync(Arg.Do<IssuedAiBlock>(issued.Add), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        SetupAiResponse(new AiResponse
        {
            ConversationContext = TestConversationContext,
            ToolCalls = [new("ask", "ask", ParseArguments(card))]
        });
        var toolResults = new List<IReadOnlyList<AiToolCallResult>>();
        _aiIntentService.ContinueWithToolResultsAsync(Arg.Any<AiConversationContext>(),
                Arg.Do<IReadOnlyList<AiToolCallResult>>(results => toolResults.Add([.. results])),
                Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new AiResponse { TextMessage = "Ready." }));

        var result = await CreateHandler(RealAskTool()).Handle(new(UserId, message,
            ClientContext: new(SupportsParts: true, PartKinds: ["choice", "question", "pickList"])), default);

        result.IsSuccess.Should().BeTrue(result.Error);
        return (issued, toolResults);
    }
}
