using System.Text.Json;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Orbit.Application.ApiKeys.Services;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Models;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Application.Goals.Services;
using Orbit.Application.Habits.Services;
using Orbit.Application.Tests.Chat.Tools;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Services;

namespace Orbit.Application.Tests.Chat;

/// <summary>Keyed <c>ai_change_plan</c> ask guards through MediatR (thomasluizon/orbit-tickets#2225, thomasluizon/orbit-tickets#2750).</summary>
public sealed class ChangePlanRepeatedAskTests : IDisposable
{
    private readonly OrbitDbContext _db = new(new DbContextOptionsBuilder<OrbitDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly ChatToolPipeline _pipeline;
    private readonly IAiIntentService _intent = Substitute.For<IAiIntentService>();
    private readonly IIssuedAiBlockStore _blockStore = Substitute.For<IIssuedAiBlockStore>();
    private readonly DateOnly _today = new(2026, 5, 1);
    private long _created;

    public ChangePlanRepeatedAskTests()
    {
        var moderation = Substitute.For<IContentModerationService>();
        moderation.CheckTextAsync(default!, default).ReturnsForAnyArgs(new ModerationResult(false, false, []));
        moderation.CheckTextAsync(default!, default!, default).ReturnsForAnyArgs(new ModerationResult(false, false, []));
        var store = new PendingAgentOperationStore(_db, Options.Create(new AgentPlatformSettings()));

        _pipeline = new ChatToolPipeline(s => s
            .AddSingleton(_db).AddSingleton(_intent).AddSingleton(_blockStore).AddSingleton(moderation)
            .AddSingleton<IGoalProgressReadSyncer>(p => new GoalProgressReadSyncer(new GenericRepository<Goal>(_db), p.GetRequiredService<IUserDateService>()))
            .AddSingleton<IGenericRepository<Habit>>(new GenericRepository<Habit>(_db)).AddSingleton<IGenericRepository<Goal>>(new GenericRepository<Goal>(_db))
            .AddSingleton<IGenericRepository<Tag>>(new GenericRepository<Tag>(_db)).AddSingleton<IGenericRepository<User>>(new GenericRepository<User>(_db))
            .AddSingleton<IPendingAgentOperationStore>(store)
            .AddSingleton<ISystemPromptBuilder, SystemPromptBuilder>().AddSingleton<IGoalCompletionService, GoalCompletionService>()
            .AddSingleton<IAgentTargetOwnershipService>(new AgentTargetOwnershipService(_db)).AddSingleton<BulkHabitReplayPlanner>()
            .AddSingleton<BulkCreateHabitsTool>().AddSingleton<BulkLogHabitsTool>().AddSingleton<BulkSkipHabitsTool>()
            .AddSingleton<IAiTool>(p => p.GetRequiredService<BulkCreateHabitsTool>())
            .AddSingleton<IAiTool>(p => p.GetRequiredService<BulkLogHabitsTool>())
            .AddSingleton<IAiTool>(p => p.GetRequiredService<BulkSkipHabitsTool>())
            .AddSingleton<IAiTool, AskTool>().AddSingleton<IAiTool, QueryHabitsTool>()
            .AddSingleton<IAiTool, BulkDeleteHabitsTool>().AddSingleton<IAiTool, BulkUpdateHabitsTool>()
            .AddSingleton(p => new AiToolRegistry(p.GetServices<IAiTool>()))
            .AddSingleton<IAgentCatalogService>(p => new AgentCatalogService(p.GetServices<IAiTool>()))
            .AddSingleton<IAgentPolicyEvaluator>(p => new AgentPolicyEvaluator(_db, p.GetRequiredService<IAgentCatalogService>(), store, p.GetRequiredService<ApiKeyManagementAuthorization>(), p.GetRequiredService<IFeatureFlagService>()))
            .AddSingleton<IPendingOperationChangePreviewer, PendingOperationChangePreviewer>()
            .AddSingleton<IAgentOperationExecutor>(p => new AgentOperationExecutor(p.GetRequiredService<IAgentCatalogService>(), p.GetRequiredService<IAgentPolicyEvaluator>(), Substitute.For<IAgentAuditService>(), p.GetRequiredService<IAgentTargetOwnershipService>(), p.GetRequiredService<ApiKeyManagementAuthorization>(), p.GetRequiredService<AiToolRegistry>(), p.GetRequiredService<IPendingOperationChangePreviewer>(), store, p.GetRequiredService<IUnitOfWork>(), NullLogger<AgentOperationExecutor>.Instance))
            .AddScoped(p => new ChatAiDependencies(_intent, p.GetRequiredService<AiToolRegistry>(), p.GetRequiredService<ISystemPromptBuilder>(), p.GetRequiredService<IAgentCatalogService>()))
            .AddScoped(p => new ChatDataDependencies(new GenericRepository<Habit>(_db), new GenericRepository<Goal>(_db), new GenericRepository<User>(_db), new GenericRepository<Tag>(_db), new GenericRepository<ChecklistTemplate>(_db), p.GetRequiredService<IFeatureFlagService>()))
            .AddScoped(p => new ChatExecutionDependencies(p.GetRequiredService<IUserDateService>(), p.GetRequiredService<IUserStreakService>(), p.GetRequiredService<IPayGateService>(), p.GetRequiredService<IUnitOfWork>(), p.GetRequiredService<IServiceScopeFactory>(), p.GetRequiredService<IAgentOperationExecutor>(), Substitute.For<IPendingClarificationStore>(), p.GetRequiredService<IGoalProgressReadSyncer>(), p.GetRequiredService<IGamificationService>(), p.GetRequiredService<IMediator>(), p.GetRequiredService<IProductAnalytics>(), p.GetRequiredService<IHabitScheduleLogReader>(), _blockStore, store, p.GetRequiredService<IPendingOperationChangePreviewer>())));

        _pipeline.User.GrantLifetimePro();
        _db.Users.Add(_pipeline.User);
        _db.SaveChanges();
        _pipeline.FeatureFlags.GetEnabledKeysForUserAsync(_pipeline.User.Id, Arg.Any<CancellationToken>()).Returns([FeatureFlagKeys.AiChangePlan]);
        _pipeline.UserDates.GetUserWeekStartDayAsync(_pipeline.User.Id, Arg.Any<CancellationToken>()).Returns(1);
        _pipeline.Streaks.RecalculateAsync(_pipeline.User.Id, cancellationToken: Arg.Any<CancellationToken>()).Returns(new UserStreakState(1, 1, _today));
        _pipeline.UnitOfWork.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task<AgentExecuteOperationResponse>>>(), Arg.Any<CancellationToken>())
            .Returns(c => c.Arg<Func<CancellationToken, Task<AgentExecuteOperationResponse>>>()(c.Arg<CancellationToken>()));
        _pipeline.UnitOfWork.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task<Result<PreparedAiBlockAnswer>>>>(), Arg.Any<CancellationToken>())
            .Returns(c => c.Arg<Func<CancellationToken, Task<Result<PreparedAiBlockAnswer>>>>()(c.Arg<CancellationToken>()));
        _blockStore.AddAsync(Arg.Any<IssuedAiBlock>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        _blockStore.CompleteAnswerAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<DateTime>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(true);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(5)]
    public async Task ChangePlanAsk_AfterTheChoiceIsAnsweredTheSameRecordsAreNotAskedAgain(int count)
    {
        var habits = Enumerable.Range(0, count).Select(_ => AddHabit("Walk")).ToArray();
        var block = IssuedAiBlock.Create(_pipeline.User.Id, count <= 4
            ? new("choice", "Which walk?", habits.Select((h, i) => new AiBlockOption(h.Id.ToString(), h.Title, $"{i + 1} of {count}")).ToArray(), [])
            : new("question", string.Empty, [], [], Questions: [new AiQuestion("records", "singleChoice", "Which walk?", [.. habits.Select(h => new AiQuestionOption(h.Id.ToString(), h.Title))])]));
        _blockStore.GetAsync(block.Id, _pipeline.User.Id, Arg.Any<CancellationToken>()).Returns(block);
        _blockStore.MarkAnsweredAsync(block.Id, _pipeline.User.Id, Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(c => { block.MarkAnswered(c.ArgAt<DateTime>(2)); return true; });
        _blockStore.CheckpointAnswerAsync(block.Id, _pipeline.User.Id, Arg.Any<DateTime>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(true);
        var answer = count <= 4 ? new AiBlockAnswer(block.Id, [habits[1].Id.ToString()]) : new AiBlockAnswer(block.Id, [], Answers: [new("records", [habits[1].Id.ToString()])]);

        var run = await ReplayAsync("Answer", "en", [[AboutAsk(habits)]], blockAnswer: answer);

        run.Issued.Should().BeEmpty("the answer settled these records");
        var failed = run.ToolResults[0].Should().ContainSingle().Subject;
        failed.Error.Should().Be("repeated_decision");
        JsonSerializer.Serialize(failed.Payload).Should().Contain("Do not ask it again");
    }

    [Fact]
    public async Task ChangePlanAsk_RefusedYesOrNoApprovalDoesNotSwitchOffRepeatedDecisionOnLaterRecordsAsk()
    {
        var water = Enumerable.Range(0, 6).Select(_ => AddHabit("Water - 710ml")).ToArray();
        var yesNo = Call("ask", "ask-approval", new { form = "question", missing_input = "preference", questions = new[] { new { id = "ok", type = "yesNo", prompt = "Quer que eu exclua?" } } });

        var run = await ReplayAsync("sim, os 2 últimos", "pt-BR", [[yesNo], [AboutAsk(water[4..])], [DeleteCall(water[4..], "Delete two")], [DeleteCall(water[4..], "Delete two")]],
            history: [new("user", "Delete two of my Water habits."), new("assistant", "Você quer excluir os 2 últimos?")]);

        run.Issued.Should().BeEmpty();
        run.ToolResults[0].Should().ContainSingle().Which.Error.Should().Be("preview_asks_approval");
        run.ToolResults[1].Should().ContainSingle().Which.Error.Should().Be("repeated_decision");
        ErrorsOf(run.ToolResults[2].Should().ContainSingle().Subject).Should().ContainSingle().Which.Code.Should().Be(ChangeListCompiler.CheckSplit);
        run.Response.PendingOperations.Should().ContainSingle();
    }

    [Fact]
    public async Task ChangePlanAsk_TheSameRefusedRecordsAskSentAgainIsIssued()
    {
        var water = Enumerable.Range(0, 6).Select(_ => AddHabit("Water - 710ml")).ToArray();

        var run = await ReplayAsync("sim, os 2 últimos", "pt-BR", [[AboutAsk(water[4..])], [AboutAsk([water[5], water[4]])]],
            history: [new("user", "Delete two of my Water habits."), new("assistant", "Você quer excluir os 2 últimos?")]);

        run.ToolResults.Should().ContainSingle().Which.Should().ContainSingle().Which.Error.Should().Be("repeated_decision");
        run.Issued.Should().ContainSingle();
    }

    /// <summary>
    /// The person named the habits to delete by their order, and the first message names the new title of the others. The model asked
    /// "Qual grupo deve ser renomeado?" twice, and the person got a question that both messages answer.
    /// </summary>
    [Fact]
    public async Task ChangePlanAsk_AQuestionAboutASplitThatTheConversationAnswersIsRefusedTwiceThenIssued()
    {
        var water = Enumerable.Range(0, 6).Select(_ => AddHabit("Water - 710ml")).ToArray();

        var run = await ReplayAsync("isso, apaga os dois últimos", "pt-BR", [[AboutAsk(water[..4])], [AboutAsk(water[..4])], [AboutAsk(water[..4])]],
            history: [new("user", "deleta dois Water - 710ml, e os outros 4 coloca Water - 1.18L"), new("assistant", "Você quer excluir os 2 últimos?")]);

        run.ToolResults.Should().HaveCount(2);
        run.ToolResults.SelectMany(round => round).Should().OnlyContain(result => result.Error == "repeated_decision");
        var second = JsonSerializer.Serialize(run.ToolResults[1][0].Payload);
        second.Should().Contain(water[4].Id.ToString()).And.Contain(water[5].Id.ToString()).And.NotContain(water[0].Id.ToString());
        run.Issued.Should().ContainSingle("a third question is issued, so the turn never ends with no answer");
    }

    [Fact]
    public async Task ChangePlanAsk_AnAskAboutOneRecordSetDoesNotSwitchOffAskNeededForAnotherSet()
    {
        var walks = new[] { AddHabit("Walk"), AddHabit("Walk") };
        var waters = new[] { AddHabit("Water"), AddHabit("Water") };

        var run = await ReplayAsync("Mark the water as done", "en", [[AboutAsk(walks), LogCall(waters[..1])]], partKinds: ["habitList", "choice"]);

        run.ToolResults[0].SelectMany(ErrorsOf).Should().NotBeEmpty().And.OnlyContain(error => error.Code == ChangeListCompiler.AskNeeded);
    }

    [Fact]
    public async Task ChangePlanAsk_AnAskRefusedAsAnsweredForOneSetStillLetsAskNeededRefuseTheChangeOnAnotherSetOnce()
    {
        var water = Enumerable.Range(0, 6).Select(_ => AddHabit("Water - 710ml")).ToArray();
        var walks = new[] { AddHabit("Walk"), AddHabit("Walk") };

        var run = await ReplayAsync("sim, os 2 últimos", "pt-BR", [[AboutAsk(water[4..])], [LogCall(walks[..1])], [LogCall(walks[..1])]],
            history: [new("user", "Delete two of my Water habits."), new("assistant", "Você quer excluir os 2 últimos?")], partKinds: ["habitList", "choice"]);

        run.ToolResults[0].Should().ContainSingle().Which.Error.Should().Be("repeated_decision");
        run.ToolResults[1].SelectMany(ErrorsOf).Should().NotBeEmpty().And.OnlyContain(error => error.Code == ChangeListCompiler.AskNeeded);
        run.ToolResults[2].SelectMany(ErrorsOf).Should().NotContain(error => error.Code == ChangeListCompiler.AskNeeded, "ask_needed refuses a record set once");
    }

    [Fact]
    public async Task ChangePlanAsk_ARepeatedDecisionRefusalLetsTheChangeOnTheChosenRecordRun()
    {
        var waters = new[] { AddHabit("Water"), AddHabit("Water"), AddHabit("Water") };

        var run = await ReplayAsync("the last one", "en", [[AboutAsk(waters)], [DeleteCall(waters[2..], "Delete one")]],
            history: [new("user", "Delete one of my Water habits."), new("assistant", "Which one do you want to delete, the first or the last?")]);

        run.ToolResults[0].Should().ContainSingle().Which.Error.Should().Be("repeated_decision");
        run.ToolResults[1].Should().NotContain(result => ErrorsOf(result).Any(error => error.Code == ChangeListCompiler.AskNeeded));
        run.Response.PendingOperations.Should().ContainSingle();
    }

    [Fact]
    public async Task ChangePlanAsk_AnAnsweredAskRefusalFollowedByAnIssuedAskDoesNotForceAnsweredAskFeedback()
    {
        var water = Enumerable.Range(0, 6).Select(_ => AddHabit("Water - 710ml")).ToArray();
        var preference = Call("ask", "ask-when", new { form = "choice", missing_input = "preference", question = "Quando?", options = new[] { new { id = "now", label = "Agora" }, new { id = "later", label = "Depois" } } });
        var feedbacks = new List<string?>();

        var run = await ReplayAsync("sim, os 2 últimos", "pt-BR", [[AboutAsk(water[4..])], [preference]],
            history: [new("user", "Delete two of my Water habits."), new("assistant", "Você quer excluir os 2 últimos?")], feedbacks: feedbacks);

        run.ToolResults.Should().ContainSingle().Which.Should().ContainSingle().Which.Error.Should().Be("repeated_decision");
        run.Issued.Should().ContainSingle();
        feedbacks.Should().NotContain(item => item != null && item.StartsWith("The person already answered", StringComparison.Ordinal));
    }

    private Habit AddHabit(string title)
    {
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.OneTime, _pipeline.User.Id, title, null, null,
            DueDate: _today, CreatedAtUtc: DateTime.UtcNow.AddMinutes(-10).AddTicks(Interlocked.Increment(ref _created)))).Value;
        _db.Habits.Add(habit);
        _db.SaveChanges();
        return habit;
    }

    private static AiToolCall Call(string name, string id, object args) => new(name, id, JsonSerializer.SerializeToElement(args));
    private static AiToolCall AboutAsk(IEnumerable<Habit> habits) => Call("ask", "ask", new { form = "choice", missing_input = "record_selection", question = "Which one?", about = habits.Select(h => h.Id.ToString()) });
    private static AiToolCall DeleteCall(IEnumerable<Habit> habits, string words) => Call("bulk_delete_habits", "delete", new
    {
        habit_ids = habits.Select(h => h.Id),
        delete_counts = new[] { new { title = habits.First().Title, count = habits.Count(), words } }
    });
    private static AiToolCall LogCall(IEnumerable<Habit> habits) => Call("bulk_log_habits", "log", new { habit_ids = habits.Select(h => h.Id) });

    private static ChangeError[] ErrorsOf(AiToolCallResult result) =>
        JsonSerializer.SerializeToElement(result.Payload) is { ValueKind: JsonValueKind.Object } payload
        && payload.TryGetProperty("errors", out var errors) ? errors.Deserialize<ChangeError[]>() ?? [] : [];

    private sealed record TurnRun(ChatResponse Response, IReadOnlyList<ChatBlockPart> Issued, List<IReadOnlyList<AiToolCallResult>> ToolResults);

    private async Task<TurnRun> ReplayAsync(string message, string language, AiToolCall[][] rounds,
        List<ChatHistoryMessage>? history = null, AiBlockAnswer? blockAnswer = null, string[]? partKinds = null, List<string?>? feedbacks = null)
    {
        _pipeline.User.SetLanguage(language);
        var replies = rounds.Select(calls => new AiResponse { ConversationContext = new AiConversationContext { Messages = new List<object>(), Options = new object() }, ToolCalls = calls })
            .Append(new AiResponse { TextMessage = "Ready." }).ToArray();
        _intent.SendWithToolsAsync(Arg.Any<AiToolRequest>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>()).Returns(Result.Success(replies[0]));
        var toolResults = new List<IReadOnlyList<AiToolCallResult>>();
        var next = 1;
        _intent.ContinueWithToolResultsAsync(Arg.Any<AiConversationContext>(), Arg.Do<IReadOnlyList<AiToolCallResult>>(r => toolResults.Add([.. r])), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(c => { var ctx = c.ArgAt<AiConversationContext>(0); feedbacks?.Add(ctx.ResponseValidationFeedback); ctx.ResponseValidationFeedback = null; return Result.Success(replies[Math.Min(next++, replies.Length - 1)]); });

        var result = await _pipeline.Mediator.Send(new ProcessUserChatCommand(_pipeline.User.Id, message, History: history, BlockAnswer: blockAnswer,
            ClientContext: new(SupportsParts: true, PartKinds: partKinds ?? ["habitList", "choice", "question"], SupportsHabitListCard: true, SupportsDatedHabitListCard: true, SupportsPendingOperationChanges: true)));
        result.IsSuccess.Should().BeTrue(result.Error);
        return new(result.Value, result.Value.Parts?.OfType<ChatBlockPart>().ToArray() ?? [], toolResults);
    }

    public void Dispose() { _pipeline.Dispose(); _db.Dispose(); }
}
