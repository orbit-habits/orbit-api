using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Application.Gamification;
using Orbit.Application.Gamification.Queries;
using Orbit.Application.Gamification.Services;
using Orbit.Application.Habits.Queries;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Services;
using Orbit.Infrastructure.Tests.Controllers;

namespace Orbit.Infrastructure.Tests.Persistence;

public sealed class CleanDayAchievementTests : IDisposable
{
    private static readonly DateOnly Today = new(2026, 7, 17);

    private readonly SqliteOrbitDbContextFactory _factory = new();
    private readonly IUserDateService _dates = Substitute.For<IUserDateService>();
    private readonly User _user = User.Create("Clean days", "clean-days@example.com").Value;

    public CleanDayAchievementTests()
    {
        _dates.GetUserTodayAsync(_user.Id, Arg.Any<CancellationToken>()).Returns(Today);
        _factory.Context.Users.Add(_user);
    }

    public void Dispose() => _factory.Dispose();

    [Theory]
    [InlineData(30, null, true)]
    [InlineData(29, null, false)]
    [InlineData(60, 31, true)]
    [InlineData(60, 30, false)]
    public async Task ReadOfGamification_CleanDaysWithNoLog_GrantsBadHabitBreakerAtThirty(
        int startedDaysAgo, int? slippedDaysAgo, bool granted)
    {
        await SeedHabitToAvoidAsync(startedDaysAgo, slippedDaysAgo);
        var gamification = Gamification();

        var first = await gamification.ReconcileFoundingAchievementsAsync(_user.Id);
        var second = await gamification.ReconcileFoundingAchievementsAsync(_user.Id);

        first.Contains(AchievementDefinitions.BadHabitBreaker).Should().Be(granted);
        second.Should().BeEmpty();
        _factory.Context.UserAchievements
            .Count(achievement => achievement.AchievementId == AchievementDefinitions.BadHabitBreaker)
            .Should().Be(granted ? 1 : 0);
    }

    [Fact]
    public async Task ProfileRead_AllFoundingAchievementsHeld_StillGrantsBadHabitBreaker()
    {
        await SeedHabitToAvoidAsync(30, null);
        string[] founding =
        [
            AchievementDefinitions.Liftoff, AchievementDefinitions.FirstOrbit, AchievementDefinitions.MissionControl,
            AchievementDefinitions.GoalCrusher, AchievementDefinitions.OnboardingComplete
        ];
        _factory.Context.UserAchievements.AddRange(founding.Select(id => UserAchievement.Create(_user.Id, id)));
        await _factory.Context.SaveChangesAsync();
        await using var provider = RealMediator.Create(RegisterReadPorts);

        var profile = await RealMediator.Of(provider).Send(new GetGamificationProfileQuery(_user.Id));

        profile.IsSuccess.Should().BeTrue(profile.Error);
        profile.Value.UserAchievements.Select(achievement => achievement.AchievementId)
            .Should().Contain(AchievementDefinitions.BadHabitBreaker);
    }

    [Fact]
    public async Task ReconciliationJob_PicksUpAPersonWithAHabitToAvoidUntilTheGrant()
    {
        await SeedHabitToAvoidAsync(40, null);
        _factory.Context.UserAchievements.Add(UserAchievement.Create(_user.Id, AchievementDefinitions.FirstOrbit));
        await _factory.Context.SaveChangesAsync();
        var reader = new FoundingAchievementReader(_factory.Context);

        var before = await reader.ReadCandidatePageAsync(null, 100);
        _factory.Context.UserAchievements.Add(UserAchievement.Create(_user.Id, AchievementDefinitions.BadHabitBreaker));
        await _factory.Context.SaveChangesAsync();
        var after = await reader.ReadCandidatePageAsync(null, 100);

        before.Select(candidate => candidate.UserId).Should().Equal(_user.Id);
        after.Should().BeEmpty();
    }

    [Fact]
    public async Task DailySummaryRead_GrantsBadHabitBreaker_AndTheChatToolReadDoesNot()
    {
        await SeedHabitToAvoidAsync(31, null);
        await using var provider = RealMediator.Create(RegisterReadPorts);
        var mediator = RealMediator.Of(provider);

        var chat = await new GetDailySummaryTool(mediator, _dates).ExecuteAsync(
            JsonDocument.Parse("{}").RootElement, _user.Id, CancellationToken.None);
        var grantedByChat = IsGranted();
        var read = await mediator.Send(
            new GetDailySummaryQuery(_user.Id, Today, Today, "en", GenerateNarrative: false));

        chat.Success.Should().BeTrue(chat.Error);
        grantedByChat.Should().BeFalse();
        read.IsSuccess.Should().BeTrue(read.Error);
        IsGranted().Should().BeTrue();
    }

    [Theory]
    [InlineData(29, false)]
    [InlineData(30, true)]
    public async Task LogPath_GrantsAtThirtyCleanDays_NotAtAThirtyDayStreak(int startedDaysAgo, bool granted)
    {
        var habit = await SeedHabitToAvoidAsync(startedDaysAgo, null);

        await Gamification().ProcessHabitLogged(_user.Id, habit.Id);

        IsGranted().Should().Be(granted);
    }

    [Theory]
    [InlineData(10, null, 10)]
    [InlineData(60, 11, 10)]
    [InlineData(45, null, 30)]
    public async Task AchievementCard_HabitToAvoid_ShowsTheLongestCleanRunOutOfThirty(
        int startedDaysAgo, int? slippedDaysAgo, int expected)
    {
        await SeedHabitToAvoidAsync(startedDaysAgo, slippedDaysAgo);
        await SeedHabitToAvoidAsync(3, null);
        var service = new AchievementProgressService(
            new GenericRepository<Habit>(_factory.Context),
            new GenericRepository<HabitLog>(_factory.Context),
            new GenericRepository<Goal>(_factory.Context), _dates);

        var metrics = await service.LoadAsync(_user, new HashSet<string>(), CancellationToken.None);

        var card = AchievementDefinitions.GetById(AchievementDefinitions.BadHabitBreaker)!;
        AchievementProgressCalculator.Compute(card, metrics, false).Should().Be((expected, 30));
    }

    private bool IsGranted() => _factory.Context.UserAchievements
        .Any(achievement => achievement.AchievementId == AchievementDefinitions.BadHabitBreaker);

    private IGamificationService Gamification() => RealGoalCompletion.CreateGamification(
        _factory.Context, new UnitOfWork(_factory.Context, new DatabaseConnectionSettings()), _dates);

    private void RegisterReadPorts(IServiceCollection services)
    {
        var context = _factory.Context;
        services.AddSingleton<IGenericRepository<Habit>>(new GenericRepository<Habit>(context))
            .AddSingleton<IGenericRepository<User>>(new GenericRepository<User>(context))
            .AddSingleton<IGenericRepository<HabitLog>>(new GenericRepository<HabitLog>(context))
            .AddSingleton<IGenericRepository<Goal>>(new GenericRepository<Goal>(context))
            .AddSingleton<IGenericRepository<UserAchievement>>(new GenericRepository<UserAchievement>(context))
            .AddSingleton<IUnitOfWork>(new UnitOfWork(context, new DatabaseConnectionSettings()))
            .AddSingleton<IHabitSummaryLogReader>(new HabitSummaryLogReader(context))
            .AddSingleton<IHabitScheduleLogReader>(new HabitScheduleLogReader(context))
            .AddSingleton<IHabitSchedulePageLoader>(new HabitSchedulePageLoader(context))
            .AddSingleton<IRepeatReminderReader>(new RepeatReminderReader(context, _dates, TimeProvider.System))
            .AddSingleton<IAchievementProgressService, AchievementProgressService>()
            .AddSingleton<IPayGateService, PayGateService>()
            .AddSingleton(Substitute.For<IAppConfigService>())
            .AddSingleton(Substitute.For<IFeatureFlagService>())
            .AddSingleton(Substitute.For<ISummaryService>())
            .AddSingleton(_dates)
            .AddSingleton(Gamification());
    }

    private async Task<Habit> SeedHabitToAvoidAsync(int startedDaysAgo, int? slippedDaysAgo)
    {
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, _user.Id, "Smoking",
            FrequencyUnit.Day, 1, Today.AddDays(-startedDaysAgo), IsBadHabit: true)).Value;
        if (slippedDaysAgo is int days)
            habit.Log(Today.AddDays(-days), advanceDueDate: false).IsSuccess.Should().BeTrue();
        _factory.Context.Habits.Add(habit);
        await _factory.Context.SaveChangesAsync();
        return habit;
    }
}
