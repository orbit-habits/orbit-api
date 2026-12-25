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
/// The product rule of the one-call change: when the model sends one single call for each of 80 records, the whole chat handler
/// makes one write call, one preview that holds the 80 records, one pending operation and, after approval, one command.
/// The pipeline is the real one: the chat handler, the policy and the executor, the previewer, the pending store and the MediatR
/// handlers of <see cref="ChatToolPipeline"/>. Only the model is a double.
/// </summary>
public sealed partial class ChatWriteHoldHandlerTests
{
    private const int EightyRecords = 80;

    private sealed record OneCallKind(string Target, string Field, string? Command, Func<OneCallWorld, int, object> Single);

    /// <summary>The records of one run: the pipeline that holds them and the ids that the single calls name.</summary>
    private sealed class OneCallWorld(ChatToolPipeline pipeline, Guid userId, DateOnly today)
    {
        public ChatToolPipeline Pipeline { get; } = pipeline;
        public List<Habit> Habits { get; } = [];
        public List<Goal> Goals { get; } = [];
        public Tag Tag { get; } = Tag.Create(userId, "Focus", "#336699").Value;
        public Habit Parent { get; } = Habit.Create(new HabitCreateParams(HabitSchedule.OneTime, userId, "Parent", null, null, today)).Value;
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
        ["update_habit"] = new("bulk_update_habits", "items", nameof(Orbit.Application.Habits.Commands.BulkUpdateHabitsCommand),
            (world, index) => new { habit_id = world.Habits[index].Id, description = "Shared" }),
        ["move_habit_parent"] = new("move_habit_parent", "items", "Move",
            (world, index) => new { habit_id = world.Habits[index].Id, parent_id = world.Parent.Id }),
        ["delete_habit"] = new("bulk_delete_habits", "habit_ids", nameof(Orbit.Application.Habits.Commands.BulkDeleteHabitsCommand),
            (world, index) => new { habit_id = world.Habits[index].Id }),
        ["log_habit"] = new("bulk_log_habits", "revised_items", nameof(Orbit.Application.Habits.Commands.BulkLogHabitsCommand),
            (world, index) => new { habit_id = world.Habits[index].Id, date = world.Today.AddDays(-(index % 5)).ToString("yyyy-MM-dd") }),
        ["unlog_habit"] = new("unlog_habit", "items", "BulkUnlogHabitsCommand",
            (world, index) => new { habit_id = world.Habits[index].Id, date = world.Today.ToString("yyyy-MM-dd") }),
        ["assign_tags"] = new("assign_tags", "habit_ids", null,
            (world, index) => new { habit_id = world.Habits[index].Id, tag_ids = new[] { world.Tag.Id } }),
        ["create_goal"] = new("create_goal", "items", "CreateGoal",
            (_, index) => new { title = $"Goal {index}", target_value = 10, unit = "times" }),
        ["delete_goal"] = new("delete_goal", "items", "DeleteGoal",
            (world, index) => new { goal_id = world.Goals[index].Id }),
        ["create_tag"] = new("create_tag", "items", "CreateTag",
            (_, index) => new { name = $"Tag {index}", color = "#336699" }),
        ["update_checklist"] = new("update_checklist", "items", "Checklist",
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
        if (tool == "move_habit_parent")
            world.Pipeline.Habits.Add(world.Parent);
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
            new MoveHabitParentTool(mediator, pipeline.HabitRepository),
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
            new QueryHabitsTool(pipeline.HabitRepository, pipeline.Users, pipeline.UserDates, _scheduleLogReader),
            new AskTool(new BulkCreateHabitsTool(mediator),
                new BulkLogHabitsTool(mediator, pipeline.HabitRepository, pipeline.UserDates, planner),
                new BulkSkipHabitsTool(mediator, pipeline.HabitRepository, pipeline.UserDates, planner), pipeline.UserDates)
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
            new ChatDataDependencies(pipeline.HabitRepository, pipeline.GoalRepository, pipeline.Users, pipeline.TagRepository,
                pipeline.ChecklistTemplateRepository, _featureFlagService),
            new ChatAiDependencies(_aiIntentService, registry, _promptBuilder, catalog),
            new ChatExecutionDependencies(pipeline.UserDates, _userStreakService, _payGate, _unitOfWork, _scopeFactory, counting,
                _clarificationStore, _goalProgressReadSyncer, _gamificationService, mediator, _productAnalytics, _scheduleLogReader,
                Substitute.For<IIssuedAiBlockStore>(), _pendingOperationStore),
            _handlerLogger, Substitute.For<IAppConfigService>(), Orbit.Application.Tests.ModerationTestDouble.Clean());
        var revisions = new PendingOperationRevisionService(_pendingOperationStore, previewer,
            new RevisePendingOperationRequestValidator(), registry);
        return new OneCallRun(pipeline, executor, handler, reached, held, commands, revisions);
    }

    [Theory]
    [MemberData(nameof(OneCallToolNames))]
    public async Task Handle_EightySingleCallsOfOneKind_MakeOneWriteCallOnePreviewOnePendingOperationAndOneCommand(string tool)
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
        var forwarded = new List<AiToolCallResult>();
        _aiIntentService.ContinueWithToolResultsAsync(Arg.Any<AiConversationContext>(), Arg.Any<IReadOnlyList<AiToolCallResult>>(),
                Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                forwarded.AddRange(call.ArgAt<IReadOnlyList<AiToolCallResult>>(1));
                return Result.Success(new AiResponse { TextMessage = "Review the changes." });
            });

        var result = await run.Handler.Handle(new ProcessUserChatCommand(_userId, "Change all of them",
            ClientContext: new AgentClientContext(SupportsPendingOperationChanges: true)), CancellationToken.None);

        result.IsSuccess.Should().BeTrue(result.Error);
        run.Reached.Should().ContainSingle("80 single calls make one write call").Which.OperationId.Should().Be(kind.Target);
        run.Reached[0].Arguments.GetProperty(kind.Field).GetArrayLength().Should().Be(EightyRecords);
        forwarded.Should().HaveCount(EightyRecords).And.OnlyContain(item => item.Success);
        var pending = result.Value.PendingOperations.Should().ContainSingle("one preview").Subject;
        PreviewedRecords(pending, kind.Field).Should().Be(EightyRecords, "the one preview holds the 80 records");
        _dbContext.PendingAgentOperations.Where(item => item.ConsumedAtUtc == null).Should().ContainSingle("one pending operation");
        _pendingOperationStore.GetExecution(_userId, pending.Id)!.OperationId.Should().Be(kind.Target);
        commands.Names.Should().NotContain(name => name.EndsWith("Command"), "nothing writes before approval");

        var execution = _pendingOperationStore.GetExecution(_userId, pending.Id)!;
        var confirmation = _pendingOperationStore.Confirm(_userId, pending.Id)!;
        var approved = await run.Executor.ExecuteAsync(new AgentExecuteOperationRequest(_userId, execution.OperationId,
            execution.Arguments, execution.Surface, AgentAuthMethod.Jwt, ConfirmationToken: confirmation.ConfirmationToken));

        approved.Operation.Status.Should().Be(AgentOperationStatus.Succeeded, approved.Operation.PolicyReason);
        var written = commands.Names.Where(name => name.EndsWith("Command")).ToList();
        if (kind.Command is null)
            written.Should().BeEmpty("the tool of this kind writes through its own unit of work, with no command");
        else if (tool == "log_habit")
            written.Should().Equal(nameof(Orbit.Application.Habits.Commands.BulkLogHabitsCommand),
                nameof(Orbit.Application.Referrals.Commands.CheckReferralCompletionCommand));
        else
            written.Should().ContainSingle("one command after approval").Which.Should().Contain(kind.Command);
    }

    /// <summary>The records of a preview: its items, or the entries of the array field that the one item of the kind holds.</summary>
    private static int PreviewedRecords(PendingAgentOperation pending, string field)
    {
        if (pending.Items!.Count > 1)
            return pending.Items.Count;
        var held = pending.Items.SelectMany(item => item.Fields).FirstOrDefault(change => change.Field == field);
        return held?.ProposedValue is { ValueKind: JsonValueKind.Array } array ? array.GetArrayLength() : pending.Items.Count;
    }
}
