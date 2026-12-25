using System.Linq.Expressions;
using System.Text.Json;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Orbit.Application.Common;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Models;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Chat.Validators;
using Orbit.Application.Goals.Services;
using Orbit.Application.Tests.Chat.Tools;
using Orbit.Application.Tests.Chat;
using Orbit.Application.Tests.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Services;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>
/// The model may send one call for each of 80 records. The person still gets one card with one approval that saves all of them.
/// The pipeline is the real one: the chat handler, the policy and the executor, the previewer, the pending store and the MediatR
/// handlers of <see cref="ChatToolPipeline"/>. Only the model is a double.
/// </summary>
public sealed partial class ChatWriteHoldHandlerTests
{
    private const int EightyRecords = 80;

    private readonly List<AiToolOutput> _roundResults = [];

    private static AiToolCall Call(string name, string id, object arguments) => new(name, id, JsonSerializer.SerializeToElement(arguments));

    private Task<Result<ChatResponse>> RunRoundsAsync(OneCallRun run, string message, AiToolCall first, params AiToolCall[][] next) =>
        RunTurnAsync(run, message, [first], next);

    /// <summary>One turn: the calls of the first model response, then one response for each later round, then the answer.</summary>
    private Task<Result<ChatResponse>> RunTurnAsync(OneCallRun run, string message, AiToolCall[] first, params AiToolCall[][] next)
    {
        _aiIntentService.SendWithToolsAsync(Arg.Any<AiToolRequest>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new AiResponse { ToolCalls = first, ConversationContext = new() }));
        var replies = next.Select(calls => Result.Success(new AiResponse { ToolCalls = calls, ConversationContext = new() }))
            .Append(Result.Success(new AiResponse { TextMessage = "Review the changes." })).ToArray();
        _aiIntentService.ContinueAsync(Arg.Any<AiConversationContext>(), Arg.Do<IReadOnlyList<AiToolOutput>>(_roundResults.AddRange),
                Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(replies[0], replies[1..]);
        return run.Handler.Handle(new ProcessUserChatCommand(_userId, message, ClientContext: new AgentClientContext(
            SupportsParts: true, SupportsPendingOperationChanges: true, PartKinds: ["choice", "question", "pickList"])), CancellationToken.None);
    }

    private sealed record OneCallKind(string? Command, Func<OneCallWorld, int, object> Single);

    /// <summary>The records of one run: the pipeline that holds them and the ids that the single calls name.</summary>
    private sealed class OneCallWorld(ChatToolPipeline pipeline, Guid userId, DateOnly today)
    {
        public ChatToolPipeline Pipeline { get; } = pipeline;
        public List<Habit> Habits { get; } = [];
        public List<Goal> Goals { get; } = [];
        public Tag Tag { get; } = Tag.Create(userId, "Focus", "#336699").Value;
        public Guid UserId { get; } = userId;
        public DateOnly Today { get; } = today;

        public void AddHabits(bool logged = false)
        {
            for (var index = 0; index < EightyRecords; index++)
            {
                var habit = Habit.Create(new HabitCreateParams(HabitSchedule.OneTime, UserId, $"Habit {index}", null, null, Today)).Value;
                if (logged)
                    habit.Log(Today);
                Habits.Add(habit);
                Pipeline.Habits.Add(habit);
            }
        }

        public void AddGoals()
        {
            for (var index = 0; index < EightyRecords; index++)
            {
                var goal = Goal.Create(UserId, $"Goal {index}", 10, "times").Value;
                Goals.Add(goal);
                Pipeline.Goals.Add(goal);
            }
        }
    }

    private static readonly IReadOnlyDictionary<string, OneCallKind> OneCallKinds = new Dictionary<string, OneCallKind>
    {
        ["delete_habit"] = new("BulkDeleteHabitsCommand", (world, index) => new { habit_id = world.Habits[index].Id }),
        ["log_habit"] = new("BulkLogHabitsCommand",
            (world, index) => new { habit_id = world.Habits[index].Id, date = world.Today.AddDays(-(index % 5)).ToString("yyyy-MM-dd") }),
        ["unlog_habit"] = new("BulkUnlogHabitsCommand", (world, index) => new { habit_id = world.Habits[index].Id, date = world.Today.ToString("yyyy-MM-dd") }),
        ["assign_tags"] = new(null, (world, index) => new { habit_id = world.Habits[index].Id, tag_ids = new[] { world.Tag.Id } }),
        ["create_goal"] = new("BulkCreateGoalsCommand", (_, index) => new { title = $"Goal {index}", target_value = 10, unit = "times" }),
        ["delete_goal"] = new("BulkDeleteGoalsCommand", (world, index) => new { goal_id = world.Goals[index].Id }),
        ["create_tag"] = new("BulkCreateTagsCommand", (_, index) => new { name = $"Tag {index}", color = "#336699" }),
        ["update_checklist"] = new("BulkUpdateChecklistCommand",
            (world, index) => new { habit_id = world.Habits[index].Id, checklist_items = new[] { new { text = $"Step {index}", is_checked = false } } })
    };

    public static TheoryData<string> OneCallToolNames => [.. OneCallKinds.Keys];

    private sealed class CommandLog
    {
        public List<string> Names { get; } = [];
    }

    /// <summary>Records the name of each command that runs through the MediatR pipeline.</summary>
    private sealed class CommandLogBehavior<TRequest, TResponse>(CommandLog log) : IPipelineBehavior<TRequest, TResponse> where TRequest : notnull
    {
        public Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken)
        {
            log.Names.Add(typeof(TRequest).Name);
            return next(cancellationToken);
        }
    }

    private static void SeedOneCallWorld(OneCallWorld world, string tool)
    {
        if (tool is "create_goal" or "create_tag")
            return;
        if (tool == "delete_goal")
        {
            world.AddGoals();
            return;
        }
        world.AddHabits(logged: tool == "unlog_habit");
        if (tool == "assign_tags")
            world.Pipeline.Tags.Add(world.Tag);
    }

    private sealed record OneCallRun(ChatToolPipeline Pipeline, AgentOperationExecutor Executor, ProcessUserChatCommandHandler Handler,
        List<AgentExecuteOperationRequest> Reached, List<AgentExecuteOperationResponse> Held, CommandLog Commands,
        PendingOperationRevisionService Revisions);

    private OneCallRun BuildOneCallRun(CommandLog commands, ChatToolPipeline pipeline)
    {
        pipeline.UserList.Add(_user);
        pipeline.UnitOfWork.PassThroughTransactions<Result<Orbit.Application.Habits.Commands.BulkUnlogResult>>();
        pipeline.UserDates.GetUserTodayAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Today);
        pipeline.HabitRepository.ProjectAsync(Arg.Any<Expression<Func<Habit, bool>>>(),
                Arg.Any<Func<IQueryable<Habit>, IQueryable<ChatHabitCandidate>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<IQueryable<Habit>, IQueryable<ChatHabitCandidate>>>(1)(
                pipeline.Habits.AsQueryable().Where(call.ArgAt<Expression<Func<Habit, bool>>>(0))).ToArray());
        var mediator = pipeline.Mediator;
        var payGate = pipeline.Services.GetRequiredService<IPayGateService>();
        var planner = new BulkHabitReplayPlanner(Substitute.For<IIdempotencyContext>(), Substitute.For<IIdempotencyStore>(), pipeline.UnitOfWork);
        var registry = new AiToolRegistry([
            new BulkUpdateHabitsTool(mediator),
            new BulkCreateHabitsTool(mediator),
            new CreateHabitTool(pipeline.UserDates, mediator),
            new UpdateHabitTool(pipeline.HabitRepository, pipeline.UserDates, mediator),
            new BulkDeleteHabitsTool(mediator, pipeline.HabitRepository),
            new DeleteHabitTool(mediator, pipeline.HabitRepository),
            new UnlogHabitTool(pipeline.HabitRepository, pipeline.UserDates, pipeline.UnitOfWork, payGate,
                Substitute.For<IUserStreakService>(), Substitute.For<IGoalCompletionService>(), mediator),
            new LogHabitTool(mediator, pipeline.HabitRepository, pipeline.UserDates),
            new BulkLogHabitsTool(mediator, pipeline.HabitRepository, pipeline.UserDates, planner),
            new SkipHabitTool(mediator, pipeline.HabitRepository),
            new BulkSkipHabitsTool(mediator, pipeline.HabitRepository, pipeline.UserDates, planner),
            new UndoSkipHabitTool(mediator),
            new AssignTagsTool(pipeline.HabitRepository, pipeline.TagRepository, pipeline.UnitOfWork),
            new CreateGoalTool(mediator),
            new DeleteGoalTool(mediator),
            new CreateTagTool(mediator),
            new UpdateChecklistTool(mediator, pipeline.HabitRepository),
            new ListTagsTool(mediator),
            new DeleteTagTool(mediator),
            new UpdateTagTool(mediator),
            new QueryHabitsTool(pipeline.HabitRepository, pipeline.Users, pipeline.UserDates, _scheduleLogReader)
        ]);
        var catalog = new AgentCatalogService(registry.GetAll());
        var previewer = new PendingOperationChangePreviewer(pipeline.HabitRepository, pipeline.GoalRepository, pipeline.TagRepository,
            pipeline.UserDates, registry, new DestructiveOperationPreviewer(_dbContext));
        var stepUpBridge = Substitute.For<IAgentStepUpAuthorizationBridge>();
        stepUpBridge.GetRequiredConfirmationAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((AgentConfirmationRequirement?)null);
        var executor = new AgentOperationExecutor(catalog,
            new AgentPolicyEvaluator(_dbContext, catalog, _pendingOperationStore, stepUpBridge,
                new FeatureFlagService(_dbContext, _flagCache, Substitute.For<IHostEnvironment>(), new ConfigurationBuilder().Build())),
            Substitute.For<IAgentAuditService>(), _ownership, stepUpBridge, registry, previewer, _pendingOperationStore,
            _unitOfWork, NullLogger<AgentOperationExecutor>.Instance);
        var reached = new List<AgentExecuteOperationRequest>();
        var held = new List<AgentExecuteOperationResponse>();
        var counting = Substitute.For<IAgentOperationExecutor>();
        counting.ExecuteAsync(Arg.Any<AgentExecuteOperationRequest>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            reached.Add(call.Arg<AgentExecuteOperationRequest>());
            var response = await executor.ExecuteAsync(call.Arg<AgentExecuteOperationRequest>(), call.Arg<CancellationToken>());
            held.Add(response);
            return response;
        });
        var handler = new ProcessUserChatCommandHandler(
            new ChatDataDependencies(pipeline.HabitRepository, pipeline.GoalRepository, pipeline.Users, pipeline.TagRepository, _featureFlagService),
            new ChatAiDependencies(new OfferedToolsModel(_aiIntentService, registry), registry, catalog),
            new ChatExecutionDependencies(pipeline.UserDates, _userStreakService, _payGate, _unitOfWork, _scopeFactory, counting, _gamificationService, mediator, _productAnalytics, _scheduleLogReader,
                Substitute.For<IIssuedAiBlockStore>(), _pendingOperationStore),
            _handlerLogger, Orbit.Application.Tests.ModerationTestDouble.Clean());
        var revisions = new PendingOperationRevisionService(_pendingOperationStore, previewer,
            new RevisePendingOperationRequestValidator(), registry);
        return new OneCallRun(pipeline, executor, handler, reached, held, commands, revisions);
    }

    [Theory]
    [MemberData(nameof(OneCallToolNames))]
    public async Task Handle_EightySingleCallsOfOneKind_ShareOneApprovalThatSavesAllOfThem(string tool)
    {
        var kind = OneCallKinds[tool];
        var commands = new CommandLog();
        using var pipeline = new ChatToolPipeline(services => services.AddSingleton(commands)
            .AddSingleton(typeof(IPipelineBehavior<,>), typeof(CommandLogBehavior<,>)));
        var run = BuildOneCallRun(commands, pipeline);
        var world = new OneCallWorld(pipeline, _userId, Today);
        SeedOneCallWorld(world, tool);
        _dbContext.Goals.AddRange(world.Goals);
        _dbContext.SaveChanges();
        var calls = Enumerable.Range(0, EightyRecords)
            .Select(index => new AiToolCall(tool, $"call_{index}", JsonSerializer.SerializeToElement(kind.Single(world, index)))).ToList();
        _aiIntentService.SendWithToolsAsync(Arg.Any<AiToolRequest>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new AiResponse { ToolCalls = calls, ConversationContext = new() }));
        var forwarded = new List<AiToolOutput>();
        _aiIntentService.ContinueAsync(Arg.Any<AiConversationContext>(), Arg.Any<IReadOnlyList<AiToolOutput>>(),
            Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                forwarded.AddRange(call.ArgAt<IReadOnlyList<AiToolOutput>>(1));
                return Result.Success(new AiResponse { TextMessage = "Review the changes." });
            });

        var result = await run.Handler.Handle(new ProcessUserChatCommand(_userId, "Change all of them",
            ClientContext: new AgentClientContext(SupportsPendingOperationChanges: true)), CancellationToken.None);

        result.IsSuccess.Should().BeTrue(result.Error);
        run.Reached.Should().HaveCount(EightyRecords);
        forwarded.Should().HaveCount(EightyRecords).And.OnlyContain(item => item.Error() == null);
        var pending = result.Value.PendingOperations.Should().ContainSingle("one approval saves the 80 changes").Subject;
        pending.Items.Should().HaveCount(EightyRecords);
        AccountChangeSet.Read(_pendingOperationStore.GetExecution(_userId, pending.Id)!.Arguments).Should().HaveCount(EightyRecords);
        commands.Names.Should().NotContain(name => name.EndsWith("Command"), "nothing writes before approval");

        var execution = _pendingOperationStore.GetExecution(_userId, pending.Id)!;
        var confirmation = _pendingOperationStore.Confirm(_userId, pending.Id)!;
        var approved = await run.Executor.ExecuteAsync(new AgentExecuteOperationRequest(_userId, execution.OperationId,
            execution.Arguments, execution.Surface, AgentAuthMethod.Jwt, ConfirmationToken: confirmation.ConfirmationToken));

        approved.Operation.Status.Should().Be(AgentOperationStatus.Succeeded, approved.Operation.PolicyReason);
        var written = commands.Names.Where(name => name.EndsWith("Command")).ToList();
        if (kind.Command is null) written.Should().BeEmpty("the tool of this kind writes through its own unit of work, with no command");
        else written.Where(name => name == kind.Command).Should().ContainSingle("the calls of one tool join into one command");
    }

    /// <summary>The tool for one habit has no array form, so one approval cannot run 80 of its calls. The person gets cards that each save.</summary>
    [Fact]
    public async Task Handle_EightyUpdatesOfOneHabitEach_GiveCardsThatEachSave()
    {
        var commands = new CommandLog();
        using var pipeline = NewLoggedPipeline(commands);
        var run = BuildOneCallRun(commands, pipeline);
        var world = new OneCallWorld(pipeline, _userId, Today);
        world.AddHabits();
        var calls = world.Habits.Select((habit, index) => Call("update_habit", $"call_{index}", new { habit_id = habit.Id, description = "Shared" })).ToArray();

        var result = await RunTurnAsync(run, "Describe all of them", calls);

        result.IsSuccess.Should().BeTrue(result.Error);
        var cards = result.Value.PendingOperations!;
        cards.Count.Should().BeInRange(2, 10);
        cards.SelectMany(card => card.Items!).Select(item => item.EntityId).Should().BeEquivalentTo(world.Habits.Select(habit => (Guid?)habit.Id));
        foreach (var card in cards)
        {
            var execution = _pendingOperationStore.GetExecution(_userId, card.Id)!;
            var approved = await run.Executor.ExecuteAsync(new AgentExecuteOperationRequest(_userId, execution.OperationId, execution.Arguments,
                execution.Surface, AgentAuthMethod.Jwt, ConfirmationToken: _pendingOperationStore.Confirm(_userId, card.Id)!.ConfirmationToken));
            approved.Operation.Status.Should().Be(AgentOperationStatus.Succeeded, approved.Operation.PolicyReason);
        }
        world.Habits.Should().OnlyContain(habit => habit.Description == "Shared");
    }
}
