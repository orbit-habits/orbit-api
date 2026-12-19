using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Tests.Chat.Tools;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>
/// Each way a write call of a change list can prepare no preview (thomasluizon/orbit-tickets#2909): the call needs no
/// change, so the other changes keep their preview, or it is a typed error that the model can repair.
/// </summary>
public sealed partial class ChatWriteHoldHandlerTests
{
    private const string WaitingYoga = "You already have a preview waiting to create Yoga. Approve it, or ask me to prepare a new one.";
    private const string ReviewFirst = "Review the preview before approving.\n\n";

    private static readonly object CreateYoga = new
    {
        habits = new[] { new { title = "Yoga", frequency_unit = "Day", frequency_quantity = 1 } },
        request_actions = new[] { "create" }
    };

    private (OneCallRun Run, AiToolCall Rename) OutcomeAccount(ChatToolPipeline pipeline, params string[] titles)
    {
        var run = BuildOneCallRun(new CommandLog(), pipeline);
        var habits = new[] { "Leitura" }.Concat(titles)
            .Select(title => Habit.Create(new HabitCreateParams(HabitSchedule.OneTime, _userId, title, null, null, Today)).Value).ToArray();
        foreach (var habit in habits)
            pipeline.Habits.Add(habit);
        return (run, Call("bulk_update_habits", "rename",
            new { request_actions = new[] { "edit" }, items = new[] { new { habit_id = habits[0].Id, updates = new { title = "Livro" } } } }));
    }

    private Task<Result<ChatResponse>> RunChangeRoundsAsync(OneCallRun run, params AiToolCall[][] rounds)
    {
        EnableChangePlanFlag();
        var replies = rounds.Skip(1).Select(calls => Result.Success(new AiResponse { ToolCalls = calls, ConversationContext = new() }))
            .Append(Result.Success(new AiResponse { TextMessage = "Review the changes." })).ToArray();
        _roundResults.Clear();
        _aiIntentService.SendWithToolsAsync(Arg.Any<AiToolRequest>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new AiResponse { ToolCalls = rounds[0], ConversationContext = new() }));
        _aiIntentService.ContinueWithToolResultsAsync(Arg.Any<AiConversationContext>(), Arg.Do<IReadOnlyList<AiToolCallResult>>(_roundResults.AddRange),
                Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(replies[0], replies[1..]);
        return run.Handler.Handle(new ProcessUserChatCommand(_userId, "Change them.", History: [new("user", "Hi.")],
            ClientContext: new AgentClientContext(SupportsParts: true, SupportsPendingOperationChanges: true,
                PartKinds: ["choice", "question", "pickList"])), CancellationToken.None);
    }

    private static string[] PreviewedNames(Result<ChatResponse> result) =>
        [.. (result.Value.PendingOperations ?? []).SelectMany(pending => pending.Items ?? []).Select(item => item.EntityName).Order(StringComparer.Ordinal)];

    private string[] ModelErrors() => [.. _roundResults.Where(item => !item.Success).Select(item => JsonSerializer.Serialize(item.Payload))];

    [Theory]
    [InlineData("merged", new[] { "Leitura" }, null)]
    [InlineData("logged", new[] { "Leitura" }, null)]
    [InlineData("repeated-title", new[] { "Leitura", "Yoga" }, ReviewFirst + WaitingYoga)]
    [InlineData("repeated-title-next-round", new[] { "Leitura", "Yoga" }, ReviewFirst + WaitingYoga)]
    [InlineData("repeated-create-alone", new[] { "Yoga" }, ReviewFirst + WaitingYoga)]
    public async Task ChangeList_ACallThatNeedsNoChange_KeepsThePreviewOfTheOtherChanges(string way, string[] previewed, string? answer)
    {
        using var pipeline = new ChatToolPipeline();
        var (run, rename) = OutcomeAccount(pipeline, "Agua");
        var water = pipeline.Habits.Single(habit => habit.Title == "Agua");
        water.Log(Today);
        var create = Call("bulk_create_habits", "create", CreateYoga);
        var same = Call("bulk_create_habits", "again", CreateYoga);
        var weekly = Call("bulk_create_habits", "again",
            new { habits = new[] { new { title = "Yoga", frequency_unit = "Week", frequency_quantity = 1 } }, request_actions = new[] { "create" } });
        AiToolCall[][] rounds = way switch
        {
            "merged" => [[rename, rename with { Id = "twice" }]],
            "logged" => [[rename, Call("bulk_log_habits", "log", new { habit_ids = new[] { water.Id }, request_actions = new[] { "log" } })]],
            "repeated-title" => [[create, weekly, rename]],
            "repeated-title-next-round" => [[create], [same, rename]],
            _ => [[create], [same]]
        };

        var result = await RunChangeRoundsAsync(run, rounds);

        result.IsSuccess.Should().BeTrue(result.Error);
        ModelErrors().Should().BeEmpty();
        PreviewedNames(result).Should().Equal(previewed);
        if (answer is not null)
            result.Value.AiMessage.Should().Be(answer);
    }

    [Theory]
    [InlineData(true, ReviewFirst + WaitingYoga, new[] { "Leitura" })]
    [InlineData(false, WaitingYoga, new string[0])]
    public async Task ChangeList_ACreateThatWaitsFromAnEarlierTurn_PreparesNoSecondPreview(bool renames, string answer, string[] previewed)
    {
        using var pipeline = new ChatToolPipeline();
        var (run, rename) = OutcomeAccount(pipeline);
        var create = Call("bulk_create_habits", "create", CreateYoga);
        var earlier = (await RunChangeRoundsAsync(run, [[create]])).Value.PendingOperations.Should().ContainSingle().Subject;

        var result = await RunChangeRoundsAsync(run, [renames ? [create, rename] : [create]]);

        result.IsSuccess.Should().BeTrue(result.Error);
        ModelErrors().Should().BeEmpty();
        PreviewedNames(result).Should().Equal(previewed);
        result.Value.AiMessage.Should().Be(answer);
        _pendingOperationStore.IsAwaitingConfirmation(_userId, earlier.Id).Should().BeTrue();
    }

    [Theory]
    [InlineData("name", "record_not_found", "I couldn't find this habit: Zumba. Which habit would you like to use?")]
    [InlineData("filter", "record_not_found", "I couldn't find this habit: Zumba. Which habit would you like to use?")]
    [InlineData("two-matches", "ambiguous_record", "For Corr, I found: Corrida longa, Corrida curta. Which habit would you like to use?")]
    public async Task ChangeList_ANameThatResolvesToNoOneHabit_HoldsNothingAndAsksWhichHabit(string way, string code, string question)
    {
        using var pipeline = new ChatToolPipeline();
        var (run, rename) = OutcomeAccount(pipeline, "Corrida longa", "Corrida curta");
        var miss = way == "filter"
            ? Call("bulk_delete_habits", "miss", new { filter = new { search = "Zumba" }, request_actions = new[] { "delete" } })
            : Call("bulk_log_habits", "miss", new { habit_ids = new[] { way == "name" ? "Zumba" : "Corr" }, request_actions = new[] { "log" } });

        var result = await RunChangeRoundsAsync(run, [[rename, miss]]);

        result.IsSuccess.Should().BeTrue(result.Error);
        result.Value.PendingOperations.Should().BeNullOrEmpty();
        result.Value.AiMessage!.Replace("Corrida curta, Corrida longa", "Corrida longa, Corrida curta").Should().Be(question);
        ModelErrors().Should().NotBeEmpty().And.OnlyContain(error => error.Contains(code) && error.Contains(way == "two-matches" ? "Corrida curta" : "Zumba"));
    }

    [Theory]
    [InlineData("create_goal", "Read 10 books")]
    [InlineData("link_habits_to_goal", "Read 5 books")]
    public async Task ChangeList_AnEmptyHabitList_PreparesThePreview(string tool, string previewed)
    {
        using var pipeline = new ChatToolPipeline();
        var (run, rename) = OutcomeAccount(pipeline);
        var existing = Goal.Create(_userId, "Read 5 books", 5, "books").Value;
        pipeline.Goals.Add(existing);
        _dbContext.Goals.Add(existing);
        _dbContext.SaveChanges();
        var goal = tool == "create_goal"
            ? Call(tool, "goal", new { title = "Read 10 books", target_value = 10, unit = "books", habit_ids = Array.Empty<string>(), request_actions = new[] { "create" } })
            : Call(tool, "goal", new { goal_id = existing.Id, habit_ids = Array.Empty<string>(), request_actions = new[] { "edit" } });

        var result = await RunChangeRoundsAsync(run, [[rename, goal]]);

        ModelErrors().Should().BeEmpty();
        PreviewedNames(result).Should().Equal("Leitura", previewed);
    }
}
