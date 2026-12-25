using System.Text.Json;
using FluentAssertions;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Models;
using Orbit.Application.Tests.Chat.Tools;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Models;
using NSubstitute;

namespace Orbit.Application.Tests.Commands.Chat;

public sealed partial class ChatWriteHoldHandlerTests
{
    private const string ServerError = "We hit an error on our side";
    private const string NotPrepared = "The change could not be prepared.";

    private static readonly object Yoga = new { habits = new[] { new { title = "Yoga", frequency_unit = "Day", frequency_quantity = 1 } } };

    private AiToolCall RenameLeitura(Habit habit) => Call("bulk_update_habits", "rename", new
    {
        items = new[] { new { habit_id = habit.Id, updates = new { title = "Livro" } } }
    });

    private static IEnumerable<string> PreviewedNames(Result<ChatResponse> result) =>
        (result.Value.PendingOperations ?? []).SelectMany(pending => pending.Items ?? []).Select(item => item.EntityName);

    private string RoundPayloads() => JsonSerializer.Serialize(_roundResults.Select(item => item.Text));

    private (OneCallRun Run, Habit Habit, CommandLog Commands, ChatToolPipeline Pipeline) NoPreviewWorld(params string[] more)
    {
        var commands = new CommandLog();
        var pipeline = new ChatToolPipeline();
        var run = BuildOneCallRun(commands, pipeline);
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.OneTime, _userId, "Leitura", null, null, Today)).Value;
        pipeline.Habits.Add(habit);
        foreach (var title in more)
            pipeline.Habits.Add(Habit.Create(new HabitCreateParams(HabitSchedule.OneTime, _userId, title, null, null, Today)).Value);
        return (run, habit, commands, pipeline);
    }

    [Fact]
    public async Task Handle_AGoalWithAnEmptyHabitListGivesThePreviewOfAGoalWithNoHabit()
    {
        var (run, habit, _, pipeline) = NoPreviewWorld();
        using var disposable = pipeline;
        var goal = Call("create_goal", "goal", new { title = "Read 10 books", target_value = 10, unit = "books", habit_ids = Array.Empty<string>() });

        var result = await RunCallsAsync(run, "Rename Leitura to Livro and create a goal to read 10 books.", [RenameLeitura(habit), goal]);

        PreviewedNames(result).Should().BeEquivalentTo("Leitura", "Read 10 books");
        result.Value.AiMessage.Should().NotContain(ServerError);
        RoundPayloads().Should().NotContain(NotPrepared);
    }

    [Fact]
    public async Task Handle_ATitleThatAnEarlierRoundHoldsKeepsTheFirstPreviewAndTheRename()
    {
        var (run, habit, _, pipeline) = NoPreviewWorld();
        using var disposable = pipeline;

        var result = await RunRoundsAsync(run, "Create Yoga daily and rename Leitura to Livro.", Call("bulk_create_habits", "c1", Yoga),
            [Call("bulk_create_habits", "c2", Yoga), RenameLeitura(habit)]);

        PreviewedNames(result).Should().BeEquivalentTo("Yoga", "Leitura");
        result.Value.AiMessage.Should().NotContain(ServerError);
        RoundPayloads().Should().NotContain(NotPrepared);
    }

    [Fact]
    public async Task Handle_TheSameCreateInTwoRoundsKeepsTheFirstPreview()
    {
        var (run, _, _, pipeline) = NoPreviewWorld();
        using var disposable = pipeline;

        var result = await RunRoundsAsync(run, "Create Yoga daily.", Call("bulk_create_habits", "c1", Yoga), [Call("bulk_create_habits", "c2", Yoga)]);

        PreviewedNames(result).Should().Equal("Yoga");
        result.Value.AiMessage.Should().NotContain(ServerError);
        RoundPayloads().Should().NotContain(NotPrepared);
    }

    private Task<Result<ChatResponse>> RunCallsAsync(OneCallRun run, string message, AiToolCall[] calls,
        List<ChatHistoryMessage>? history = null)
    {
        _aiIntentService.SendWithToolsAsync(Arg.Any<AiToolRequest>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new AiResponse { ToolCalls = calls, ConversationContext = new() }));
        _aiIntentService.ContinueAsync(Arg.Any<AiConversationContext>(), Arg.Do<IReadOnlyList<AiToolOutput>>(_roundResults.AddRange),
            Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new AiResponse { TextMessage = "Review the changes." }));
        return run.Handler.Handle(new ProcessUserChatCommand(_userId, message, History: history, ClientContext: new AgentClientContext(
            SupportsParts: true, SupportsPendingOperationChanges: true, PartKinds: ["choice", "question", "pickList"])), CancellationToken.None);
    }
}
