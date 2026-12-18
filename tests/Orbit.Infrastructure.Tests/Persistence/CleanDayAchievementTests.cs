using FluentAssertions;
using NSubstitute;
using Orbit.Application.Gamification;
using Orbit.Application.Gamification.Services;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Services;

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
    [InlineData(31, null, true)]
    [InlineData(29, null, false)]
    [InlineData(60, 31, true)]
    [InlineData(60, 30, false)]
    [InlineData(60, 0, false)]
    public async Task ReadOfGamification_CleanDaysWithNoLog_GrantsBadHabitBreakerAtThirty(
        int startedDaysAgo, int? slippedDaysAgo, bool granted)
    {
        await SeedHabitToAvoidAsync(startedDaysAgo, slippedDaysAgo);
        var gamification = RealGoalCompletion.CreateGamification(
            _factory.Context, new UnitOfWork(_factory.Context, new DatabaseConnectionSettings()), _dates);

        var first = await gamification.ReconcileFoundingAchievementsAsync(_user.Id);
        var second = await gamification.ReconcileFoundingAchievementsAsync(_user.Id);

        first.Contains(AchievementDefinitions.BadHabitBreaker).Should().Be(granted);
        second.Should().BeEmpty();
        _factory.Context.UserAchievements
            .Count(achievement => achievement.AchievementId == AchievementDefinitions.BadHabitBreaker)
            .Should().Be(granted ? 1 : 0);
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

    private async Task SeedHabitToAvoidAsync(int startedDaysAgo, int? slippedDaysAgo)
    {
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, _user.Id, "Smoking",
            FrequencyUnit.Day, 1, Today.AddDays(-startedDaysAgo), IsBadHabit: true)).Value;
        if (slippedDaysAgo is int days)
            habit.Log(Today.AddDays(-days), advanceDueDate: false).IsSuccess.Should().BeTrue();
        _factory.Context.Habits.Add(habit);
        await _factory.Context.SaveChangesAsync();
    }
}
