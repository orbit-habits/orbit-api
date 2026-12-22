using FluentAssertions;
using NSubstitute;
using Orbit.Application.Gamification;
using Orbit.Application.Gamification.Services;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Tests.Persistence;

public sealed class SkippedRowsTotalCompletionTests : IDisposable
{
    private static readonly DateOnly Today = new(2026, 7, 31);

    private readonly SqliteOrbitDbContextFactory _factory = new();
    private readonly IUserDateService _dates = Substitute.For<IUserDateService>();
    private readonly User _user = User.Create("Skipper", "skipper@example.com").Value;

    public SkippedRowsTotalCompletionTests()
    {
        _user.GrantLifetimePro();
        _dates.GetUserTodayAsync(_user.Id, Arg.Any<CancellationToken>()).Returns(Today);
        _factory.Context.Users.Add(_user);
    }

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task ProcessHabitLogged_OnlySkippedFlexibleRow_DoesNotGrantLiftoff()
    {
        var read = Habit.Create(new HabitCreateParams(
            HabitSchedule.Flexible, _user.Id, "Read", FrequencyUnit.Week, 3, Today)).Value;
        read.SkipFlexible(Today).IsSuccess.Should().BeTrue();
        _factory.Context.Habits.Add(read);
        await _factory.Context.SaveChangesAsync();

        await Gamification().ProcessHabitLogged(_user.Id, read.Id);

        _factory.Context.UserAchievements
            .Where(a => a.UserId == _user.Id)
            .Select(a => a.AchievementId)
            .ToList()
            .Should().NotContain(AchievementDefinitions.Liftoff);
    }

    [Fact]
    public async Task ProcessHabitLogged_SkippedRowsBesideOneCompletion_StillGrantsLiftoffOnTheCompletion()
    {
        var read = Habit.Create(new HabitCreateParams(
            HabitSchedule.Flexible, _user.Id, "Read", FrequencyUnit.Week, 3, Today.AddDays(-2))).Value;
        read.SkipFlexible(Today.AddDays(-2)).IsSuccess.Should().BeTrue();
        read.SkipFlexible(Today.AddDays(-1)).IsSuccess.Should().BeTrue();
        read.Log(Today, advanceDueDate: false).IsSuccess.Should().BeTrue();
        _factory.Context.Habits.Add(read);
        await _factory.Context.SaveChangesAsync();

        var result = await Gamification().ProcessHabitLogged(_user.Id, read.Id);

        result.Should().NotBeNull();
        result!.NewAchievementIds.Should().Contain(AchievementDefinitions.Liftoff);
    }

    [Fact]
    public async Task AchievementProgress_SkippedFlexibleRows_AreNotCountedAsCompletions()
    {
        var read = Habit.Create(new HabitCreateParams(
            HabitSchedule.Flexible, _user.Id, "Read", FrequencyUnit.Week, 7, Today.AddDays(-4))).Value;
        for (var offset = 4; offset >= 1; offset--)
            read.SkipFlexible(Today.AddDays(-offset)).IsSuccess.Should().BeTrue();
        read.Log(Today, advanceDueDate: false).IsSuccess.Should().BeTrue();
        _factory.Context.Habits.Add(read);
        await _factory.Context.SaveChangesAsync();
        var service = new AchievementProgressService(
            new GenericRepository<Habit>(_factory.Context),
            new GenericRepository<HabitLog>(_factory.Context),
            new GenericRepository<Goal>(_factory.Context),
            _dates);

        var metrics = await service.LoadAsync(_user, new HashSet<string>(), CancellationToken.None);

        metrics.TotalCompletions.Should().Be(1);
    }

    private IGamificationService Gamification() => RealGoalCompletion.CreateGamification(
        _factory.Context, new UnitOfWork(_factory.Context, new DatabaseConnectionSettings()), _dates);
}
