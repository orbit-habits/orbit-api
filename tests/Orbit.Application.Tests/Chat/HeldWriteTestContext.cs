using System.Linq.Expressions;
using System.Text.Json;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Orbit.Application.Auth.Services;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Chat.Validators;
using Orbit.Application.Common;
using Orbit.Application.Goals.Commands;
using Orbit.Application.Goals.Services;
using Orbit.Application.Habits.Commands;
using Orbit.Application.Tests.Chat.Tools;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Chat;

internal sealed class HeldWriteTestContext : IDisposable
{
    private readonly ChatToolPipeline _pipeline;
    private readonly AsyncLocal<bool> _insideDispatch = new();
    public Guid UserId { get; } = Guid.NewGuid();
    public DateOnly Today { get; } = new(2026, 9, 30);
    public IMediator Mediator => _pipeline.Mediator;
    public IUnitOfWork UnitOfWork { get; } = Substitute.For<IUnitOfWork>();
    public IUserDateService Dates { get; } = Substitute.For<IUserDateService>();
    public IBillingService Billing => _pipeline.Billing;
    public IEmailService Email => _pipeline.Email;
    public List<Entity> Records { get; } = [];
    public List<Entity> Added { get; } = [];
    public List<object> Commands { get; } = [];
    public List<CheckChatCommandQuery> Checks { get; } = [];
    public Habit Habit { get; }
    public Goal Goal { get; }
    public Tag Tag { get; }
    public Habit ForeignHabit { get; }
    public Goal ForeignGoal { get; }
    private Habit SecondHabit { get; }
    private Goal SecondGoal { get; }
    public string DeletionCode { get; }
    public EmailChallengeService Challenges => _pipeline.Services.GetRequiredService<EmailChallengeService>();

    public HeldWriteTestContext()
    {
        var user = User.Create("Reader", "reader@example.com").Value;
        UserId = user.Id;
        Habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, UserId, "Read", FrequencyUnit.Day, 1,
            Today.AddDays(-4))).Value;
        Goal = Goal.Create(UserId, "Books", 20m, "books").Value;
        Tag = Tag.Create(UserId, "Study", "#7c3aed").Value;
        var foreignUser = Guid.NewGuid();
        ForeignHabit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, foreignUser, "Foreign", FrequencyUnit.Day, 1, Today)).Value;
        ForeignGoal = Goal.Create(foreignUser, "Foreign", 20m, "books").Value;
        SecondHabit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, UserId, "Walk", FrequencyUnit.Day, 1, Today)).Value;
        SecondGoal = Goal.Create(UserId, "Walks", 20m, "walks").Value;
        Records.AddRange([Habit, Goal, Tag, user, ForeignHabit, ForeignGoal]);
        Dates.GetUserTodayAsync(UserId, Arg.Any<CancellationToken>()).Returns(Today);
        Dates.GetUserWeekStartDayAsync(UserId, Arg.Any<CancellationToken>()).Returns(0);
        RunTransactions<int>();
        RunTransactions<bool>();
        RunTransactions<Result<int>>();
        RunTransactions<(BulkLogResult, Exception?, int)>();
        RunTransactions<ToolResult>();
        RunTransactions<Result>();
        RunTransactions<Result<ToolResult>>();
        RunTransactions<Result<Guid>>();
        RunTransactions<Result<string>>();
        RunTransactions<Result<SkipHabitResponse>>();
        RunTransactions<Result<LogHabitCommandHandler.PersistedLog>>();
        RunTransactions<Result<Goal>>();
        RunTransactions<Result<BulkCreateResult>>();
        RunTransactions<Result<BulkLogResult>>();
        RunTransactions<Result<BulkSkipResult>>();
        RunTransactions<Result<BulkHabitMutationResult>>();
        RunTransactions<Result<DateTime>>();
        RunTransactions<IReadOnlyList<GoalCompletionUpdate>>();
        RunTransactions<GoalCompletionUpdate?>();
        RunTransactions<AgentExecuteOperationResponse>();
        UnitOfWork.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task>>(0)(call.ArgAt<CancellationToken>(1)));
        var challengeDatabase = new ChallengeTestDatabase();
        DeletionCode = "123456";
        challengeDatabase.Seed($"delete:{user.Email}", DeletionCode);
        _pipeline = new ChatToolPipeline(services =>
        {
            services.Insert(0, ServiceDescriptor.Transient(typeof(IPipelineBehavior<,>), typeof(DispatchLog<,>)));
            services.AddSingleton(this);
            services.AddSingleton(UnitOfWork);
            services.AddSingleton(Dates);
            services.AddSingleton(new BulkHabitReplayPlanner(Substitute.For<IIdempotencyContext>(),
                Substitute.For<IIdempotencyStore>(), UnitOfWork));
            services.AddSingleton<IEmailChallengeStore>(challengeDatabase.Store());
            RegisterRepository<Habit>(services);
            RegisterRepository<HabitLog>(services);
            RegisterRepository<Goal>(services);
            RegisterRepository<GoalProgressLog>(services);
            RegisterRepository<Tag>(services);
            RegisterRepository<User>(services);
            RegisterRepository<ChecklistTemplate>(services);
            RegisterRepository<Notification>(services);
            RegisterRepository<PushSubscription>(services);
            RegisterRepository<ApiKey>(services);
            RegisterRepository<GoogleCalendarSyncSuggestion>(services);
            RegisterRepository<SentReminder>(services);
            RegisterRepository<HabitSkipUndo>(services);
            var rateLimits = Substitute.For<IDistributedRateLimitService>();
            rateLimits.TryAcquireAsync(default!, default!, default).ReturnsForAnyArgs(
                new Orbit.Domain.Models.DistributedRateLimitDecision(true, 3, 1, DateTime.UnixEpoch));
            services.AddSingleton(rateLimits);
            services.AddSingleton(Substitute.For<IHabitEmojiInferenceService>())
                .AddSingleton<IGoalCompletionService, GoalCompletionService>()
                .AddTransient<CreateHabitRepositories>()
                .AddTransient<BulkCreateHabitsRepositories>()
                .AddTransient<LogHabitRepositories>()
                .AddTransient<LogHabitServices>()
                .AddTransient<BulkLogServices>()
                .AddTransient<SkipHabitRepositories>()
                .AddTransient<GoalRepositories>();
        });
        _pipeline.Sessions.RevokeAllSessionsAsync(UserId, Arg.Any<CancellationToken>()).Returns(Result.Success());
    }

    public IGenericRepository<T> Repository<T>() where T : Entity => _pipeline.Services.GetRequiredService<IGenericRepository<T>>();

    private void RunTransactions<T>()
    {
        UnitOfWork.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task<T>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task<T>>>(0)(call.ArgAt<CancellationToken>(1)));
        UnitOfWork.ExecuteReplayableInTransactionAsync(Arg.Any<Func<CancellationToken, Task<T>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task<T>>>(0)(call.ArgAt<CancellationToken>(1)));
        UnitOfWork.ExecuteInSavepointAsync(Arg.Any<Func<CancellationToken, Task<T>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task<T>>>(0)(call.ArgAt<CancellationToken>(1)));
    }

    private void RegisterRepository<T>(IServiceCollection services) where T : Entity
    {
        var repository = Substitute.For<IGenericRepository<T>>();
        IReadOnlyList<T> Select(Expression<Func<T, bool>> predicate) => Records.OfType<T>().Where(predicate.Compile()).ToList();
        repository.FindAsync(Arg.Any<Expression<Func<T, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(call => Select(call.ArgAt<Expression<Func<T, bool>>>(0)));
        repository.FindAsync(Arg.Any<Expression<Func<T, bool>>>(),
                Arg.Any<Func<IQueryable<T>, IQueryable<T>>>(), Arg.Any<CancellationToken>())
            .Returns(call => Select(call.ArgAt<Expression<Func<T, bool>>>(0)));
        repository.FindTrackedAsync(Arg.Any<Expression<Func<T, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(call => Select(call.ArgAt<Expression<Func<T, bool>>>(0)));
        repository.FindTrackedAsync(Arg.Any<Expression<Func<T, bool>>>(),
                Arg.Any<Func<IQueryable<T>, IQueryable<T>>>(), Arg.Any<CancellationToken>())
            .Returns(call => Select(call.ArgAt<Expression<Func<T, bool>>>(0)));
        repository.FindOneTrackedAsync(Arg.Any<Expression<Func<T, bool>>>(),
                Arg.Any<Func<IQueryable<T>, IQueryable<T>>>(), Arg.Any<CancellationToken>())
            .Returns(call => Select(call.ArgAt<Expression<Func<T, bool>>>(0)).FirstOrDefault());
        repository.AnyAsync(Arg.Any<Expression<Func<T, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(call => Select(call.ArgAt<Expression<Func<T, bool>>>(0)).Count > 0);
        repository.GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => Records.OfType<T>().FirstOrDefault(record => record.Id == call.ArgAt<Guid>(0)));
        repository.AddAsync(Arg.Any<T>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            Added.Add(call.ArgAt<T>(0));
            Records.Add(call.ArgAt<T>(0));
            return Task.CompletedTask;
        });
        repository.CountAsync(Arg.Any<Expression<Func<T, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(call => Select(call.ArgAt<Expression<Func<T, bool>>>(0)).Count);
        repository.TryRefreshAsync(Arg.Any<T>(), Arg.Any<CancellationToken>()).Returns(true);
        repository.TryRefreshRangeAsync(Arg.Any<IReadOnlyCollection<T>>(), Arg.Any<CancellationToken>()).Returns(true);
        services.AddSingleton(repository);
    }

    public IAiTool Tool(string name)
    {
        var typeName = string.Concat(name.Split('_').Select(part => char.ToUpperInvariant(part[0]) + part[1..])) + "Tool";
        var type = typeof(IAiTool).Assembly.GetTypes().Single(type => type.Name == typeName);
        return (IAiTool)ActivatorUtilities.CreateInstance(_pipeline.Services, type);
    }

    public string Expand(string json)
    {
        var namesGoals = json.Contains("goal_id", StringComparison.Ordinal);
        if (json.Contains("$second", StringComparison.Ordinal))
        {
            Entity second = namesGoals ? SecondGoal : SecondHabit;
            if (!Records.Contains(second)) Records.Add(second);
            json = json.Replace("$second", second.Id.ToString());
        }

        return json.Replace("$habit", Habit.Id.ToString())
            .Replace("$goal", Goal.Id.ToString()).Replace("$tag", Tag.Id.ToString())
            .Replace("$code", DeletionCode)
            .Replace("$foreign", namesGoals ? ForeignGoal.Id.ToString() : ForeignHabit.Id.ToString());
    }

    public async Task<(PendingOperationRevisionResult Result, JsonElement Arguments)> ReviseAsync(
        IAiTool tool, string argumentsJson, string editsJson)
    {
        var original = JsonSerializer.Deserialize<JsonElement>(Expand(argumentsJson));
        var current = original;
        var pendingId = Guid.NewGuid();
        var store = Substitute.For<IPendingAgentOperationStore>();
        store.GetExecution(UserId, pendingId).Returns(_ => new PendingAgentOperationExecution(
            pendingId, tool.Name, tool.Name, current, AgentExecutionSurface.Chat,
            AgentConfirmationRequirement.FreshConfirmation));
        store.Revise(UserId, pendingId, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<PendingOperationChangePreview?>())
            .Returns(call =>
            {
                current = JsonSerializer.Deserialize<JsonElement>(call.ArgAt<string>(3));
                return true;
            });
        var registry = new AiToolRegistry([tool]);
        var previewer = new PendingOperationChangePreviewer(Repository<Habit>(), Repository<Goal>(),
            Repository<Tag>(), Dates, registry);
        var preview = (await previewer.PreviewAsync(UserId, tool.Name, original)).Value;
        var service = new PendingOperationRevisionService(store, previewer,
            new RevisePendingOperationRequestValidator(), registry);
        var edits = JsonSerializer.Deserialize<JsonElement>(Expand(editsJson));
        var result = await service.ReviseAsync(UserId, pendingId,
            new RevisePendingOperationRequest(preview!.PreviewFingerprint!,
                [new(preview.Items![0].ItemId, edits)]), CancellationToken.None);
        return (result, current);
    }

    public void Dispose() => _pipeline.Dispose();

    private sealed class DispatchLog<TRequest, TResponse>(HeldWriteTestContext context)
        : IPipelineBehavior<TRequest, TResponse> where TRequest : notnull
    {
        public async Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken)
        {
            if (request is CheckChatCommandQuery check) context.Checks.Add(check);
            else if (!context._insideDispatch.Value) context.Commands.Add(request);
            context._insideDispatch.Value = true;
            return await next(cancellationToken);
        }
    }
}
