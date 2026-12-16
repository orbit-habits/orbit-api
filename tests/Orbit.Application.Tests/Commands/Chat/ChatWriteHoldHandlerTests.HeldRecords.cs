using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Models;
using Orbit.Application.Tests.Chat.Tools;
using Orbit.Domain.Common;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>
/// A record that two rounds of one turn name with the same values counts one time in the one approval
/// (thomasluizon/orbit-tickets#2805). The pipeline is the real one, as in <c>OneCall</c>.
/// </summary>
public sealed partial class ChatWriteHoldHandlerTests
{
    private const string UnlogRequest = "Desfaça a conclusão de hoje dos meus 80 hábitos que começam com \"Lote\".";

    [Fact]
    public async Task Handle_TheSameEightyRecordsInTwoRoundsGiveOnePreviewOfEightyRecords()
    {
        var commands = new CommandLog();
        using var pipeline = new ChatToolPipeline();
        var run = BuildOneCallRun(commands, pipeline);
        var world = new OneCallWorld(pipeline, _userId, Today);
        world.AddHabits(logged: true);
        var date = Today.ToString("yyyy-MM-dd");
        AiToolCall Unlog(string id, IEnumerable<object> items) =>
            new("unlog_habit", id, JsonSerializer.SerializeToElement(new { items }));
        var first = Unlog("first", world.Habits.Select(habit => (object)new { habit_id = habit.Id }));
        var second = Unlog("second", world.Habits.AsEnumerable().Reverse().Select(habit => (object)new { habit_id = habit.Id, date }));
        _aiIntentService.SendWithToolsAsync(Arg.Any<AiToolRequest>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new AiResponse { ToolCalls = [first], ConversationContext = new() }));
        _aiIntentService.ContinueWithToolResultsAsync(Arg.Any<AiConversationContext>(), Arg.Any<IReadOnlyList<AiToolCallResult>>(),
                Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new AiResponse { ToolCalls = [second], ConversationContext = new() }),
                Result.Success(new AiResponse { TextMessage = "Review the changes." }));

        var result = await run.Handler.Handle(new ProcessUserChatCommand(_userId, UnlogRequest,
            ClientContext: new AgentClientContext(SupportsPendingOperationChanges: true)), CancellationToken.None);

        result.IsSuccess.Should().BeTrue(result.Error);
        var pending = result.Value.PendingOperations.Should().ContainSingle().Subject;
        PreviewedRecords(pending, "items").Should().Be(EightyRecords);
        run.Reached.Should().ContainSingle("the second round adds no record");
        commands.Names.Should().NotContain(name => name.EndsWith("Command"), "nothing writes before approval");
    }

    [Theory]
    [InlineData(80)]
    [InlineData(40)]
    public async Task Handle_ALogOfHabitsThatAreLoggedBesideTheirUndoGivesOnePreviewWithEachHabitOneTime(int logged)
    {
        var commands = new CommandLog();
        using var pipeline = new ChatToolPipeline();
        var run = BuildOneCallRun(commands, pipeline);
        var world = new OneCallWorld(pipeline, _userId, Today);
        world.AddHabits(logged: true);
        foreach (var habit in world.Habits.Skip(logged))
            habit.Logs.ToList().ForEach(log => habit.Unlog(log.Date));
        var ids = world.Habits.Select(habit => habit.Id).ToArray();
        AiToolCall Log(string id) => new("bulk_log_habits", id, JsonSerializer.SerializeToElement(new { habit_ids = ids }));
        var unlog = new AiToolCall("unlog_habit", "unlog", JsonSerializer.SerializeToElement(
            new { items = world.Habits.Take(logged).Select(habit => new { habit_id = habit.Id }) }));
        _aiIntentService.SendWithToolsAsync(Arg.Any<AiToolRequest>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new AiResponse { ToolCalls = [Log("log-1")], ConversationContext = new() }));
        _aiIntentService.ContinueWithToolResultsAsync(Arg.Any<AiConversationContext>(), Arg.Any<IReadOnlyList<AiToolCallResult>>(),
                Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new AiResponse { ToolCalls = [unlog], ConversationContext = new() }),
                Result.Success(new AiResponse { ToolCalls = [Log("log-2")], ConversationContext = new() }),
                Result.Success(new AiResponse { TextMessage = "Review the changes." }));

        var result = await run.Handler.Handle(new ProcessUserChatCommand(_userId, UnlogRequest,
            ClientContext: new AgentClientContext(SupportsPendingOperationChanges: true)), CancellationToken.None);

        result.IsSuccess.Should().BeTrue(result.Error);
        var pending = result.Value.PendingOperations.Should().ContainSingle().Subject;
        pending.Items!.Should().HaveCount(EightyRecords,
            "a log of a logged habit changes nothing, and a log of a habit that is not logged stays");
        pending.Items.Select(item => item.EntityId).Should().OnlyHaveUniqueItems();
    }
}
