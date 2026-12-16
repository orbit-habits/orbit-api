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
    private const string RenameCard = """{"form":"choice","missing_input":"bulk_selection","question":"O índice mostra apenas 33 dos 80 hábitos. Quer renomear somente esses 33 ou buscar o restante antes?","options":[{"id":"visible","label":"Renomear os 33","description":"Só os visíveis"},{"id":"fetch","label":"Buscar os 80","description":"Carregar os demais"}]}""";
    private const string RenameAgainCard = """{"form":"choice","missing_input":"bulk_selection","question":"O índice mostra 33 de 80. Renomeio esses 33 ou busco os demais?","options":[{"id":"visible","label":"Renomear 33","description":"Só os visíveis"},{"id":"fetch","label":"Buscar os 80","description":"Carregar os demais"}]}""";
    private const string RenameRequest = "Renomeie meus 80 hábitos de \"Lote 01\" até \"Lote 80\" para \"Rodada 01\" até \"Rodada 80\", cada um com o seu número.";
    private const string DeleteTagsRequest = "Apague as 80 etiquetas que começam com \"Etiqueta\".";

    private static AiToolCall Call(string name, string id, object arguments) => new(name, id, JsonSerializer.SerializeToElement(arguments));

    private Task<Result<ChatResponse>> RunRoundsAsync(OneCallRun run, string message, AiToolCall first, params AiToolCall[][] next)
    {
        EnableChangePlanFlag();
        _aiIntentService.SendWithToolsAsync(Arg.Any<AiToolRequest>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new AiResponse { ToolCalls = [first], ConversationContext = new() }));
        var replies = next.Select(calls => Result.Success(new AiResponse { ToolCalls = calls, ConversationContext = new() }))
            .Append(Result.Success(new AiResponse { TextMessage = "Review the changes." })).ToArray();
        _aiIntentService.ContinueWithToolResultsAsync(Arg.Any<AiConversationContext>(), Arg.Any<IReadOnlyList<AiToolCallResult>>(),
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

        var result = await RunRoundsAsync(run, RenameRequest,
            new("ask", "ask-1", JsonDocument.Parse(RenameCard).RootElement.Clone()),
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
        commands.Names.Should().NotContain(name => name.EndsWith("Command"), "nothing writes before approval");
    }

    [Fact]
    public async Task Handle_ADeleteOfTagsByNameThenTheLookupAndOneWriteGiveOnePreviewOfEighty()
    {
        var commands = new CommandLog();
        using var pipeline = new ChatToolPipeline();
        var run = BuildOneCallRun(commands, pipeline);
        var tags = Enumerable.Range(1, EightyRecords).Select(number => Tag.Create(_userId, $"Etiqueta {number:00}", "#336699").Value).ToArray();
        pipeline.Tags.AddRange(tags);
        _dbContext.Tags.AddRange(tags);
        _dbContext.SaveChanges();

        var result = await RunRoundsAsync(run, DeleteTagsRequest,
            Call("delete_tag", "by-name", new { items = tags.Select(tag => new { tag_id = tag.Name }) }),
            [Call("list_tags", "lookup", new { })],
            [Call("delete_tag", "by-id", new { items = tags.Select(tag => new { tag_id = tag.Id }) })]);

        result.IsSuccess.Should().BeTrue(result.Error);
        var pending = result.Value.PendingOperations.Should().ContainSingle().Subject;
        pending.Items.Should().HaveCount(EightyRecords);
        pending.Items!.Select(item => item.EntityId).Should().BeEquivalentTo(tags.Select(tag => tag.Id));
        commands.Names.Should().NotContain(name => name.EndsWith("Command"), "nothing writes before approval");
    }
}
