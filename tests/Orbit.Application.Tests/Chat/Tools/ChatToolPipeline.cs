using System.Linq.Expressions;
using FluentValidation;
using Hangfire;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using Orbit.Application.ApiKeys.Commands;
using Orbit.Application.ApiKeys.Services;
using Orbit.Application.Auth.Services;
using Orbit.Application.Behaviors;
using Orbit.Application.Calendar.Commands;
using Orbit.Application.Calendar.Queries;
using Orbit.Application.Calendar.Services;
using Orbit.Application.Common;
using Orbit.Application.Gamification.Services;
using Orbit.Application.Habits.Commands;
using Orbit.Application.Habits.Services;
using Orbit.Application.Subscriptions.Services;
using Orbit.Application.Connections;
using Orbit.Application.FeatureFlags;
using Orbit.Application.Goals.Services;
using Orbit.Application.Profile.Queries;
using Orbit.Application.Referrals.Commands;
using Orbit.Application.Tests.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Tests.Chat.Tools;

internal sealed class ChatToolPipeline : IDisposable
{
    private readonly ServiceProvider provider;

    public User User { get; } = User.Create("Alex", "alex@example.com").Value;
    public List<User> UserList { get; }
    public IUnitOfWork UnitOfWork { get; } = Substitute.For<IUnitOfWork>()
        .PassThroughTransactions<Result<CreateApiKeyResponse>>();
    public IUserDateService UserDates { get; } = Substitute.For<IUserDateService>();
    public IGenericRepository<User> Users { get; }
    public IGenericRepository<ChecklistTemplate> ChecklistTemplateRepository { get; }
    public List<Notification> Notifications { get; } = [];
    public IGenericRepository<Notification> NotificationRepository { get; }
    public List<Tag> Tags { get; } = [];
    public IGenericRepository<Tag> TagRepository { get; }
    public List<PushSubscription> PushSubscriptions { get; } = [];
    public List<GoogleCalendarSyncSuggestion> Suggestions { get; } = [];
    public List<ChecklistTemplate> ChecklistTemplates { get; } = [];
    public IEmailService Email { get; } = Substitute.For<IEmailService>();
    public List<ApiKey> ApiKeys { get; } = [];
    public List<Habit> Habits { get; } = [];
    public List<HabitLog> HabitLogs { get; } = [];
    public List<HabitSkipUndo> SkipUndos { get; } = [];
    public IHabitSkipUndoWriter SkipUndoWriter { get; } = Substitute.For<IHabitSkipUndoWriter>();
    public IGenericRepository<Habit> HabitRepository { get; }
    public List<Goal> Goals { get; } = [];
    public IGenericRepository<Goal> GoalRepository { get; }
    public List<Referral> Referrals { get; } = [];
    public IPushNotificationService Push { get; } = Substitute.For<IPushNotificationService>();
    public ICalendarEventFetcher Calendar { get; } = Substitute.For<ICalendarEventFetcher>();
    public List<UserAchievement> UserAchievements { get; } = [];
    public IAppConfigService AppConfig { get; } = Substitute.For<IAppConfigService>();
    public IEmailChallengeStore ChallengeStore { get; } = Substitute.For<IEmailChallengeStore>();
    public IBackgroundJobClient BackgroundJobs { get; } = Substitute.For<IBackgroundJobClient>();
    public IAuthSessionService Sessions { get; } = Substitute.For<IAuthSessionService>();
    public IAccountResetRepository AccountReset { get; } = Substitute.For<IAccountResetRepository>();
    public IBillingService Billing { get; } = Substitute.For<IBillingService>();
    public IFeatureFlagService FeatureFlags { get; } = Substitute.For<IFeatureFlagService>();
    public IUserStreakService Streaks { get; } = Substitute.For<IUserStreakService>();
    public ISummaryService Summaries { get; } = Substitute.For<ISummaryService>();
    public IRetrospectiveService Retrospectives { get; } = Substitute.For<IRetrospectiveService>();
    public IHabitRankingReader HabitRankings { get; } = Substitute.For<IHabitRankingReader>();
    public StripeSettings Stripe { get; } = new()
    {
        MonthlyPriceIdUsd = "price_monthly_usd",
        YearlyPriceIdUsd = "price_yearly_usd",
        SuccessUrl = "https://useorbit.org/billing?subscription=success",
        CancelUrl = "https://useorbit.org/billing"
    };
    public IMediator Mediator => provider.GetRequiredService<IMediator>();

    public IServiceProvider Services => provider;

    public ChatToolPipeline(Action<IServiceCollection>? configure = null)
    {
        UnitOfWork.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task<Result>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task<Result>>>()(call.Arg<CancellationToken>()));
        UnitOfWork.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task<Result<DateTime>>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task<Result<DateTime>>>>()(call.Arg<CancellationToken>()));
        UnitOfWork.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task<Result<BulkCreateResult>>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task<Result<BulkCreateResult>>>>()(call.Arg<CancellationToken>()));
        UnitOfWork.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task>>()(call.Arg<CancellationToken>()));
        UnitOfWork.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task<Result<int>>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task<Result<int>>>>()(call.Arg<CancellationToken>()));
        UnitOfWork.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task<Result<Guid>>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task<Result<Guid>>>>()(call.Arg<CancellationToken>()));
        Run(UnitOfWork, default(bool));
        Run(UnitOfWork, default((BulkLogResult, Exception?, int)));
        Run(UnitOfWork, default(IReadOnlyList<GoalCompletionUpdate>));
        Run(UnitOfWork, default(GoalCompletionUpdate?));
        Run(UnitOfWork, default(Result<LogHabitCommandHandler.PersistedLog>));
        Run(UnitOfWork, default(Result<LogHabitResponse>));
        Run(UnitOfWork, default(Result<SkipHabitResponse>));
        Run(UnitOfWork, default(Result<string>));
        UnitOfWork.ExecuteInSavepointAsync(Arg.Any<Func<CancellationToken, Task<int>>>(), Arg.Any<CancellationToken>()).Returns(c => c.Arg<Func<CancellationToken, Task<int>>>()(c.Arg<CancellationToken>()));
        UserList = [User];
        Users = Repository(UserList);
        HabitRepository = Repository(Habits);
        Orbit.Tests.Shared.RepositoryProjections.HabitReads(HabitRepository);
        Orbit.Tests.Shared.RepositoryProjections.HabitBranchReads(HabitRepository);
        var habitLogs = Repository(HabitLogs);
        habitLogs.ProjectAsync(Arg.Any<Expression<Func<HabitLog, bool>>>(),
                Arg.Any<Func<IQueryable<HabitLog>, IQueryable<SkipUndoLogState.LogState>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<IQueryable<HabitLog>, IQueryable<SkipUndoLogState.LogState>>>()(
                HabitLogs.Where(call.Arg<Expression<Func<HabitLog, bool>>>().Compile()).AsQueryable()).ToList());
        GoalRepository = Repository(Goals);
        GoalRepository.ProjectAsync(Arg.Any<Expression<Func<Goal, bool>>>(),
                Arg.Any<Func<IQueryable<Goal>, IQueryable<GoalStandardCompletionCount>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<IQueryable<Goal>, IQueryable<GoalStandardCompletionCount>>>()(
                Goals.Where(call.Arg<Expression<Func<Goal, bool>>>().Compile()).AsQueryable()).ToList());
        ChecklistTemplateRepository = Repository(ChecklistTemplates);
        NotificationRepository = Repository(Notifications);
        TagRepository = Repository(Tags);
        Calendar.FetchAsync(default!, default, default, default, default).ReturnsForAnyArgs(new List<CalendarEventItem>());
        Calendar.ListCalendarsAsync(default!, default).ReturnsForAnyArgs([new CalendarListItem("primary", "Alex", "owner", true, null, true)]);
        var tokens = Substitute.For<IGoogleTokenService>();
        tokens.GetValidAccessTokenAsync(User, Arg.Any<CancellationToken>()).Returns("token");
        var syncLock = Substitute.For<ICalendarSyncLock>();
        syncLock.TryAcquireAsync(User.Id, Arg.Any<CancellationToken>()).Returns(true);
        var inbox = Substitute.For<INotificationInboxAggregateReader>();
        inbox.ReadAsync(User.Id, Arg.Any<CancellationToken>())
            .Returns(_ => new NotificationInboxAggregate(Notifications.Count(row => !row.IsRead), Notifications.Count, "r1"));
        UserDates.GetUserTodayAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(new DateOnly(2026, 5, 1));
        UserDates.GetUserTimeZoneAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(TimeZoneInfo.Utc);

        AppConfig.GetAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(call => call.ArgAt<int>(1));
        AppConfig.GetAsync(Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(call => call.ArgAt<bool>(1));

        var flagManagement = Substitute.For<IFeatureFlagManagementService>();
        flagManagement.ManageAsync(default!, default)
            .ReturnsForAnyArgs(Result.Success(new AdminFeatureFlag("test", "Test", false, null, [])));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMemoryCache();
        services.AddMediatR(configuration =>
        {
            configuration.RegisterServicesFromAssemblyContaining<GetProfileQuery>();
            configuration.AddOpenBehavior(typeof(ConcurrencyRetryBehavior<,>));
            configuration.AddOpenBehavior(typeof(ValidationBehavior<,>));
            configuration.AddOpenBehavior(typeof(IdempotencyBehavior<,>));
        });
        services.AddValidatorsFromAssemblyContaining<GetProfileQuery>();
        services.AddSingleton(Users)
            .AddSingleton(NotificationRepository)
            .AddSingleton(TagRepository)
            .AddSingleton(Repository(PushSubscriptions))
            .AddSingleton(Repository(Suggestions))
            .AddSingleton(ChecklistTemplateRepository)
            .AddSingleton(Email)
            .AddSingleton(SupportRateLimit.Create())
            .AddSingleton(Push)
            .AddSingleton(Calendar)
            .AddSingleton(tokens)
            .AddSingleton(syncLock)
            .AddSingleton(inbox)
            .AddSingleton(TimeProvider.System)
            .AddSingleton<GetCalendarEventsRepositories>()
            .AddSingleton<CalendarAutoSyncDependencies>()
            .AddSingleton<BulkCreateHabitsRepositories>()
            .AddSingleton<CreateHabitRepositories>()
            .AddSingleton<SkipHabitRepositories>()
            .AddSingleton<BulkLogServices>()
            .AddSingleton<IGoalCompletionService, GoalCompletionService>()
            .AddSingleton(HabitRepository)
            .AddSingleton(Repository(ApiKeys))
            .AddSingleton(Repository(Referrals))
            .AddSingleton(Options.Create(new FrontendSettings { BaseUrl = "https://useorbit.org" }))
            .AddSingleton(ChallengeStore)
            .AddSingleton(BackgroundJobs)
            .AddSingleton(Sessions)
            .AddSingleton(AccountReset)
            .AddSingleton(Billing)
            .AddSingleton(Substitute.For<IGeoLocationService>())
            .AddSingleton(Substitute.For<INotionConnectionService>())
            .AddSingleton(Substitute.For<IProductAnalytics>())
            .AddSingleton(Substitute.For<IFoundingAchievementReader>())
            .AddSingleton(Options.Create(Stripe))
            .AddSingleton<IPriceResolver, PriceResolver>()
            .AddSingleton(Repository(UserAchievements))
            .AddSingleton(habitLogs)
            .AddSingleton(Repository(SkipUndos))
            .AddSingleton(SkipUndoWriter)
            .AddSingleton(Repository(new List<SentReminder>()))
            .AddSingleton(GoalRepository)
            .AddSingleton(Repository(new List<XpAwardLog>()))
            .AddSingleton<LogHabitRepositories>()
            .AddSingleton<LogHabitServices>()
            .AddSingleton<ReferralRepositories>()
            .AddSingleton<GamificationRepositories>()
            .AddSingleton<IXpAwarder, XpAwarder>()
            .AddSingleton<HabitScheduleSnapshotStore>()
            .AddSingleton<IGamificationService, GamificationService>()
            .AddSingleton<IAchievementProgressService, AchievementProgressService>()
            .AddSingleton<EmailChallengeService>()
            .AddSingleton<ApiKeyManagementAuthorization>()
            .AddSingleton(Repository(new List<StreakFreeze>()))
            .AddSingleton(UnitOfWork)
            .AddSingleton(UserDates)
            .AddSingleton(FeatureFlags)
            .AddSingleton(flagManagement)
            .AddSingleton(AppConfig)
            .AddSingleton(Substitute.For<IHabitLogReader>())
            .AddSingleton(Substitute.For<IHabitSummaryLogReader>())
            .AddSingleton(Summaries)
            .AddSingleton(Substitute.For<IHabitScheduleLogReader>())
            .AddSingleton(Substitute.For<IHabitSchedulePageLoader>())
            .AddSingleton(Substitute.For<IRepeatReminderReader>())
            .AddSingleton(Retrospectives)
            .AddSingleton(HabitRankings)
            .AddSingleton(Substitute.For<IHabitRankingTokenService>())
            .AddSingleton(Streaks)
            .AddSingleton(Substitute.For<IIdempotencyContext>())
            .AddSingleton(Substitute.For<IIdempotencyStore>())
            .AddSingleton<IPayGateService, PayGateService>()
            .AddSingleton<ProfileStreakServices>();
        configure?.Invoke(services);
        provider = services.BuildServiceProvider();
    }

    public void Dispose() => provider.Dispose();
    private static void Run<T>(IUnitOfWork work, T? _) => work.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task<T>>>(), Arg.Any<CancellationToken>()).Returns(c => c.Arg<Func<CancellationToken, Task<T>>>()(c.Arg<CancellationToken>()));

    private static IGenericRepository<T> Repository<T>(List<T> rows) where T : Entity
    {
        var repository = Substitute.For<IGenericRepository<T>>();
        List<T> Matching(Expression<Func<T, bool>> predicate) => rows.Where(predicate.Compile()).ToList();
        repository.GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => rows.SingleOrDefault(row => row.Id == call.Arg<Guid>()));
        repository.FindAsync(Arg.Any<Expression<Func<T, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(call => Matching(call.Arg<Expression<Func<T, bool>>>()));
        repository.FindAsync(Arg.Any<Expression<Func<T, bool>>>(), Arg.Any<Func<IQueryable<T>, IQueryable<T>>?>(), Arg.Any<CancellationToken>())
            .Returns(call => (call.Arg<Func<IQueryable<T>, IQueryable<T>>?>() is { } include ? include(Matching(call.Arg<Expression<Func<T, bool>>>()).AsQueryable()) : Matching(call.Arg<Expression<Func<T, bool>>>()).AsQueryable()).ToList());
        repository.FindTrackedAsync(Arg.Any<Expression<Func<T, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(call => Matching(call.Arg<Expression<Func<T, bool>>>()));
        repository.FindTrackedAsync(Arg.Any<Expression<Func<T, bool>>>(), Arg.Any<Func<IQueryable<T>, IQueryable<T>>?>(), Arg.Any<CancellationToken>())
            .Returns(call => Matching(call.Arg<Expression<Func<T, bool>>>()));
        repository.When(x => x.AddAsync(Arg.Any<T>(), Arg.Any<CancellationToken>())).Do(call => rows.Add(call.Arg<T>()));
        repository.DeleteAsync(Arg.Any<Expression<Func<T, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(call => rows.RemoveAll(call.Arg<Expression<Func<T, bool>>>().Compile().Invoke));
        repository.FindOneTrackedAsync(Arg.Any<Expression<Func<T, bool>>>(), Arg.Any<Func<IQueryable<T>, IQueryable<T>>?>(), Arg.Any<CancellationToken>())
            .Returns(call => Matching(call.Arg<Expression<Func<T, bool>>>()).SingleOrDefault());
        repository.AnyAsync(Arg.Any<Expression<Func<T, bool>>>(), Arg.Any<CancellationToken>()).Returns(c => Matching(c.Arg<Expression<Func<T, bool>>>()).Count > 0);
        repository.CountAsync(Arg.Any<Expression<Func<T, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(call => Matching(call.Arg<Expression<Func<T, bool>>>()).Count);
        repository.TryRefreshAsync(Arg.Any<T>(), Arg.Any<CancellationToken>()).Returns(true);
        repository.TryRefreshRangeAsync(Arg.Any<IReadOnlyCollection<T>>(), Arg.Any<CancellationToken>()).Returns(true);
        return repository;
    }
}
