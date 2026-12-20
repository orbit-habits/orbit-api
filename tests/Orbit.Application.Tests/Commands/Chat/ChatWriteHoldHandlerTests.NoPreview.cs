using System.Text.Json;
using FluentAssertions;
using Orbit.Application.Chat;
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

    private static readonly object Yoga = new { habits = new[] { new { title = "Yoga", frequency_unit = "Day", frequency_quantity = 1 } }, request_actions = new[] { "create" } };

    private AiToolCall RenameLeitura(Habit habit) => Call("bulk_update_habits", "rename", new
    {
        request_actions = new[] { "edit" },
        items = new[] { new { habit_id = habit.Id, updates = new { title = "Livro" } } }
    });

    private static IEnumerable<string> PreviewedNames(Result<ChatResponse> result) =>
        (result.Value.PendingOperations ?? []).SelectMany(pending => pending.Items ?? []).Select(item => item.EntityName);

    private string RoundPayloads() => JsonSerializer.Serialize(_roundResults.Select(item => new { item.Error, item.Payload }));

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

    [Theory]
    [InlineData("name")]
    [InlineData("filter")]
    public async Task Handle_ANameOrFilterThatMatchesNothingBesideARenameHoldsNothingAndAsksWhichHabit(string kind)
    {
        var (run, habit, _, pipeline) = NoPreviewWorld();
        using var disposable = pipeline;
        var nothing = kind == "name"
            ? Call("bulk_log_habits", "log", new { habit_ids = new[] { "Zumba" }, request_actions = new[] { "log" } })
            : Call("bulk_delete_habits", "delete", new { filter = new { search = "Zumba" }, request_actions = new[] { "delete" } });

        var result = await RunCallsAsync(run, "Rename Leitura to Livro and change Zumba.", [RenameLeitura(habit), nothing]);

        result.IsSuccess.Should().BeTrue(result.Error);
        PreviewedNames(result).Should().BeEmpty("a change list with an error holds nothing");
        result.Value.AiMessage.Should().Be("I couldn't find this habit: Zumba. Which habit would you like to use?")
            .And.NotContain(ServerError);
        var errors = RoundPayloads();
        errors.Should().Contain(ChangeListCompiler.RecordNotFound).And.Contain("Zumba").And.NotContain(NotPrepared);
    }

    [Fact]
    public async Task Handle_ANameThatMatchesTwoHabitsHoldsNothingAndNamesBothTitles()
    {
        var (run, habit, _, pipeline) = NoPreviewWorld("Yoga morning", "Yoga evening");
        using var disposable = pipeline;
        var log = Call("bulk_log_habits", "log", new { habit_ids = new[] { "Yoga" }, request_actions = new[] { "log" } });

        var result = await RunCallsAsync(run, "Rename Leitura to Livro and log Yoga.", [RenameLeitura(habit), log]);

        PreviewedNames(result).Should().BeEmpty();
        result.Value.AiMessage.Should().StartWith("For Yoga, I found: ").And.Contain("Yoga morning").And.Contain("Yoga evening")
            .And.EndWith("Which habit would you like to use?");
        var errors = RoundPayloads();
        errors.Should().Contain(ChangeListCompiler.RecordAmbiguous).And.Contain("Yoga morning").And.Contain("Yoga evening");
    }

    [Fact]
    public async Task Handle_AGoalWithAnEmptyHabitListGivesThePreviewOfAGoalWithNoHabit()
    {
        var (run, habit, _, pipeline) = NoPreviewWorld();
        using var disposable = pipeline;
        var goal = Call("create_goal", "goal", new { title = "Read 10 books", target_value = 10, unit = "books", habit_ids = Array.Empty<string>(), request_actions = new[] { "create" } });

        var result = await RunCallsAsync(run, "Rename Leitura to Livro and create a goal to read 10 books.", [RenameLeitura(habit), goal]);

        PreviewedNames(result).Should().BeEquivalentTo("Leitura", "Read 10 books");
        result.Value.AiMessage.Should().NotContain(ServerError);
        RoundPayloads().Should().NotContain(NotPrepared);
    }

    [Fact]
    public async Task Handle_ATitleThatTheSameResponseProposesTwiceKeepsTheFirstPreviewAndTheRename()
    {
        var (run, habit, _, pipeline) = NoPreviewWorld();
        using var disposable = pipeline;
        var weekly = new { habits = new[] { new { title = "Yoga", frequency_unit = "Week", frequency_quantity = 1 } }, request_actions = new[] { "create" } };

        var result = await RunCallsAsync(run, "Create Yoga daily and rename Leitura to Livro.",
            [Call("bulk_create_habits", "c1", Yoga), Call("bulk_create_habits", "c2", weekly), RenameLeitura(habit)]);

        PreviewedNames(result).Should().BeEquivalentTo("Yoga", "Leitura");
        result.Value.AiMessage.Should().NotContain(ServerError);
        RoundPayloads().Should().NotContain(NotPrepared).And.Contain("no_new_preview");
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

    [Fact]
    public async Task Handle_ATitleOfAWaitingPreviewOfAnEarlierTurnGivesNoSecondCreatePreview()
    {
        var (run, habit, _, pipeline) = NoPreviewWorld();
        using var disposable = pipeline;
        var first = await RunCallsAsync(run, "Create Yoga daily.", [Call("bulk_create_habits", "c1", Yoga)]);
        PreviewedNames(first).Should().Equal("Yoga");

        var second = await RunCallsAsync(run, "Create Yoga daily and rename Leitura to Livro.",
            [Call("bulk_create_habits", "c2", Yoga), RenameLeitura(habit)], History);

        var previewed = PreviewedNames(second).ToArray();
        previewed.Should().Contain("Leitura").And.NotContain("Yoga");
        RoundPayloads().Should().NotContain(NotPrepared);
        second.Value.AiMessage.Should().NotContain(ServerError);
    }

    [Fact]
    public async Task Handle_ATitleOfAWaitingPreviewOfAnEarlierTurnAloneGivesTheWaitingPreviewText()
    {
        var (run, _, _, pipeline) = NoPreviewWorld();
        using var disposable = pipeline;
        await RunCallsAsync(run, "Create Yoga daily.", [Call("bulk_create_habits", "c1", Yoga)]);

        var second = await RunCallsAsync(run, "Create Yoga daily.", [Call("bulk_create_habits", "c2", Yoga)], History);

        PreviewedNames(second).Should().BeEmpty();
        second.Value.AiMessage.Should().Be("You already have a preview waiting to create Yoga. Approve it, or ask me to prepare a new one.");
    }

    private static readonly List<ChatHistoryMessage> History =
        [new(ChatHistoryMessage.UserRole, "Create Yoga daily."), new("assistant", "Review the changes.")];

    private Task<Result<ChatResponse>> RunCallsAsync(OneCallRun run, string message, AiToolCall[] calls,
        List<ChatHistoryMessage>? history = null)
    {
        EnableChangePlanFlag();
        _aiIntentService.SendWithToolsAsync(Arg.Any<AiToolRequest>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new AiResponse { ToolCalls = calls, ConversationContext = new() }));
        _aiIntentService.ContinueWithToolResultsAsync(Arg.Any<AiConversationContext>(), Arg.Do<IReadOnlyList<AiToolCallResult>>(_roundResults.AddRange),
                Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new AiResponse { TextMessage = "Review the changes." }));
        return run.Handler.Handle(new ProcessUserChatCommand(_userId, message, History: history, ClientContext: new AgentClientContext(
            SupportsParts: true, SupportsPendingOperationChanges: true, PartKinds: ["choice", "question", "pickList"])), CancellationToken.None);
    }
}
