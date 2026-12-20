using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Models;
using Orbit.Application.Tests.Chat.Tools;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>
/// A request that names a whole set ends in one preview that holds every record (thomasluizon/orbit-tickets#2819). The
/// pipeline is the real one, as in <c>OneCall</c>. Only the model is a double, and it replays the rounds of the evidence.
/// </summary>
public sealed partial class ChatWriteHoldHandlerTests
{
    private const string RenameAgainCard = """{"form":"choice","missing_input":"bulk_selection","question":"O índice mostra 33 de 80. Renomeio esses 33 ou busco os demais?","options":[{"id":"visible","label":"Renomear 33","description":"Só os visíveis"},{"id":"fetch","label":"Buscar os 80","description":"Carregar os demais"}]}""";
    private const string DeleteTagsRequest = "Apague as 80 etiquetas que começam com \"Etiqueta\".";

    private static AiToolCall Call(string name, string id, object arguments) => new(name, id, JsonSerializer.SerializeToElement(arguments));

    private readonly List<AiToolCallResult> _roundResults = [];

    private bool _changePlan = true;

    private Task<Result<ChatResponse>> RunRoundsAsync(OneCallRun run, string message, AiToolCall first, params AiToolCall[][] next) =>
        RunTurnAsync(run, message, [first], next);

    /// <summary>One turn: the calls of the first model response, then one response for each later round. The <c>ai_change_plan</c> flag follows <see cref="_changePlan"/>.</summary>
    private Task<Result<ChatResponse>> RunTurnAsync(OneCallRun run, string message, AiToolCall[] first, params AiToolCall[][] next)
    {
        if (_changePlan)
            EnableChangePlanFlag();
        _aiIntentService.SendWithToolsAsync(Arg.Any<AiToolRequest>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new AiResponse { ToolCalls = first, ConversationContext = new() }));
        var replies = next.Select(calls => Result.Success(new AiResponse { ToolCalls = calls, ConversationContext = new() }))
            .Append(Result.Success(new AiResponse { TextMessage = "Review the changes." })).ToArray();
        _aiIntentService.ContinueWithToolResultsAsync(Arg.Any<AiConversationContext>(), Arg.Do<IReadOnlyList<AiToolCallResult>>(_roundResults.AddRange),
                Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(replies[0], replies[1..]);
        return run.Handler.Handle(new ProcessUserChatCommand(_userId, message, ClientContext: new AgentClientContext(
            SupportsParts: true, SupportsPendingOperationChanges: true, PartKinds: ["choice", "question", "pickList"])), CancellationToken.None);
    }

    [Fact]
    public async Task Handle_TheQuestionAboutTheVisibleHabitsIsRefusedTwiceAndTheLookupThenOneWriteGiveOnePreviewOfEighty()
    {
        var commands = new CommandLog();
        using var pipeline = new ChatToolPipeline();
        var run = BuildOneCallRun(commands, pipeline);
        var habits = Enumerable.Range(1, EightyRecords).Select(number =>
            Habit.Create(new HabitCreateParams(HabitSchedule.OneTime, _userId, $"Lote {number:00}", null, null, Today)).Value).ToArray();
        pipeline.Habits.AddRange(habits);

        var result = await RunRoundsAsync(run, ProcessUserChatCommandHandlerTests.RenameRequest,
            new("ask", "ask-1", JsonDocument.Parse(ProcessUserChatCommandHandlerTests.RenameCard).RootElement.Clone()),
            [new("ask", "ask-2", JsonDocument.Parse(RenameAgainCard).RootElement.Clone())],
            [Call("query_habits", "lookup", new { search = "Lote" })],
            [Call("bulk_update_habits", "rename", new
            {
                request_actions = new[] { "edit" },
                items = habits.Select((habit, index) => new { habit_id = habit.Id, updates = new { title = $"Rodada {index + 1:00}" } })
            })]);

        result.IsSuccess.Should().BeTrue(result.Error);
        var pending = result.Value.PendingOperations.Should().ContainSingle().Subject;
        pending.Items.Should().HaveCount(EightyRecords);
        pending.Items!.Select(item => item.EntityId).Should().BeEquivalentTo(habits.Select(habit => habit.Id));
        _roundResults.Take(2).Select(item => item.Error).Should().Equal("items_already_named", "items_already_named");
        commands.Names.Should().NotContain(name => name.EndsWith("Command"), "nothing writes before approval");
    }

    [Theory]
    [InlineData("delete_tag", true)]
    [InlineData("delete_tag", false)]
    [InlineData("update_tag", true)]
    [InlineData("update_tag", false)]
    public async Task Handle_AChangeOfTagsByNameThenTheLookupAndOneDeleteGiveOnePreviewOfEighty(string tool, bool items)
    {
        var commands = new CommandLog();
        using var pipeline = new ChatToolPipeline();
        var run = BuildOneCallRun(commands, pipeline);
        var tags = Enumerable.Range(1, EightyRecords).Select(number => Tag.Create(_userId, $"Etiqueta {number:00}", "#336699").Value).ToArray();
        pipeline.Tags.AddRange(tags);
        _dbContext.Tags.AddRange(tags);
        _dbContext.SaveChanges();

        object Named(Tag tag) => tool == "delete_tag" ? new { tag_id = tag.Name } : new { tag_id = tag.Name, name = "Nova", color = "#336699" };

        var result = await RunRoundsAsync(run, DeleteTagsRequest,
            Call(tool, "by-name", items ? new { items = tags.Select(Named) } : Named(tags[0])),
            [Call("list_tags", "lookup", new { })],
            [Call("delete_tag", "by-id", new { items = tags.Select(tag => new { tag_id = tag.Id }) })]);

        result.IsSuccess.Should().BeTrue(result.Error);
        var pending = result.Value.PendingOperations.Should().ContainSingle().Subject;
        pending.Items.Should().HaveCount(EightyRecords);
        pending.Items!.Select(item => item.EntityId).Should().BeEquivalentTo(tags.Select(tag => tag.Id));
        JsonSerializer.Serialize(_roundResults[0].Payload).Should().Contain("invalid_arguments").And.Contain("list_tags");
        commands.Names.Should().NotContain(name => name.EndsWith("Command"), "nothing writes before approval");
    }

    private const string RangeRequestEnd = " para \"Rodada 01\" até \"Rodada 80\", cada um com o seu número.";

    private Habit[] LoteHabits(ChatToolPipeline pipeline, int count)
    {
        var habits = Enumerable.Range(1, count).Select(number =>
            Habit.Create(new HabitCreateParams(HabitSchedule.OneTime, _userId, $"Lote {number:00}", null, null, Today)).Value).ToArray();
        pipeline.Habits.AddRange(habits.Reverse());
        return habits;
    }

    private static AiToolCall Rename(string id, IEnumerable<Habit> habits) => Call("bulk_update_habits", id, new
    {
        request_actions = new[] { "edit" },
        items = habits.Select(habit => new { habit_id = habit.Id, updates = new { title = habit.Title.Replace("Lote", "Rodada") } })
    });

    private static string Records(IEnumerable<Habit> habits) =>
        JsonSerializer.Serialize(habits.Select(habit => new { id = habit.Id.ToString(), title = habit.Title }));

    [Theory]
    [InlineData("Renomeie meus 80 hábitos de \"Lote 01\" até \"Lote 80\"", 80, true)]
    [InlineData("Renomeie meus 80 hábitos de \"Lote 1\" até \"Lote 80\"", 80, true)]
    [InlineData("Renomeie 2 dos meus 80 hábitos de \"Lote 01\" até \"Lote 80\"", 80, false)]
    [InlineData("Renomeie meus 80 hábitos de \"Lote 01\" até \"Lote 80\"", 79, false)]
    public async Task Handle_AWriteOfTheVisiblePartOfANumberedRangeGetsTheMissingHabits(string start, int owned, bool refused)
    {
        var commands = new CommandLog();
        using var pipeline = new ChatToolPipeline();
        var run = BuildOneCallRun(commands, pipeline);
        var habits = LoteHabits(pipeline, owned);

        var result = await RunRoundsAsync(run, start + RangeRequestEnd, Rename("visible", habits.Take(33)),
            refused ? [[Rename("all", habits)]] : []);

        result.IsSuccess.Should().BeTrue(result.Error);
        var pending = result.Value.PendingOperations.Should().ContainSingle().Subject;
        pending.Items.Should().HaveCount(refused ? EightyRecords : 33);
        var payloads = JsonSerializer.Serialize(_roundResults.Select(item => item.Payload));
        payloads.Contains("records_missing", StringComparison.Ordinal).Should().Be(refused);
        payloads.Contains($"\"records\":{Records(habits.Skip(33))}", StringComparison.Ordinal).Should().Be(refused);
    }

    [Fact]
    public async Task Handle_TheRefusedQuestionHoldsTheNumberedRangeAndTheNextCallIsTheOneWrite()
    {
        var commands = new CommandLog();
        using var pipeline = new ChatToolPipeline();
        var run = BuildOneCallRun(commands, pipeline);
        var habits = LoteHabits(pipeline, EightyRecords);

        var result = await RunRoundsAsync(run, ProcessUserChatCommandHandlerTests.RenameRequest,
            new("ask", "ask-1", JsonDocument.Parse(ProcessUserChatCommandHandlerTests.RenameCard).RootElement.Clone()),
            [Rename("all", habits)]);

        result.IsSuccess.Should().BeTrue(result.Error);
        result.Value.PendingOperations.Should().ContainSingle().Which.Items.Should().HaveCount(EightyRecords);
        var refusal = JsonSerializer.Serialize(_roundResults[0].Payload);
        refusal.Should().Contain($"\"records\":{Records(habits)}").And.Contain("with no lookup");
    }
}
