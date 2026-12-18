using FluentAssertions;
using NSubstitute;
using Orbit.Application.Gamification;
using Orbit.Application.Gamification.Services;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Persistence;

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
