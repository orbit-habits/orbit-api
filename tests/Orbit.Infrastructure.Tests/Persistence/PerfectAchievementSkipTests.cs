using FluentAssertions;
using NSubstitute;
using Orbit.Application.Gamification;
using Orbit.Application.Gamification.Models;
using Orbit.Application.Gamification.Services;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Tests.Persistence;

public sealed class PerfectAchievementSkipTests : IDisposable
{
    private static readonly DateOnly Today = new(2026, 7, 31);

    private readonly SqliteOrbitDbContextFactory _factory = new();
    private readonly IUserDateService _dates = Substitute.For<IUserDateService>();
    private readonly User _user = User.Create("Perfect Streak", "perfect-streak@example.com").Value;

    public PerfectAchievementSkipTests()
    {
        _user.GrantLifetimePro();
        _dates.GetUserTodayAsync(_user.Id, Arg.Any<CancellationToken>()).Returns(Today);
        _factory.Context.Users.Add(_user);
    }

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task ProcessHabitLogged_SkippedFlexibleHabitToday_DoesNotGrantPerfectDayUntilCompleted()
    {
        var read = Habit.Create(new HabitCreateParams(
            HabitSchedule.Flexible, _user.Id, "Read", FrequencyUnit.Week, 3, Today)).Value;
        var stretch = Habit.Create(new HabitCreateParams(
            HabitSchedule.Flexible, _user.Id, "Stretch", FrequencyUnit.Week, 3, Today)).Value;
        read.SkipFlexible(Today).IsSuccess.Should().BeTrue();
        stretch.Log(Today, advanceDueDate: false).IsSuccess.Should().BeTrue();
        _factory.Context.Habits.AddRange(read, stretch);
        await _factory.Context.SaveChangesAsync();

        var afterSkipAndOtherLog = await Gamification().ProcessHabitLogged(_user.Id, stretch.Id);

        afterSkipAndOtherLog.Should().NotBeNull();
        afterSkipAndOtherLog!.NewAchievementIds.Should().NotContain(AchievementDefinitions.PerfectDay);
        EarnedIds().Should().NotContain(AchievementDefinitions.PerfectDay);

        var completedRead = read.Log(Today, advanceDueDate: false);
        completedRead.IsSuccess.Should().BeTrue();
        _factory.Context.HabitLogs.Add(completedRead.Value);
        await _factory.Context.SaveChangesAsync();

        var afterBothCompleted = await Gamification().ProcessHabitLogged(_user.Id, read.Id);

        afterBothCompleted.Should().NotBeNull();
        afterBothCompleted!.NewAchievementIds.Should().Contain(AchievementDefinitions.PerfectDay);
        EarnedIds().Should().Contain(AchievementDefinitions.PerfectDay);
    }

    [Fact]
    public async Task ProcessHabitLogged_SkippedFlexibleHabitInThirtyDayWindow_BlocksPerfectWeekAndMonthUntilCompleted()
    {
        var startDate = Today.AddDays(-29);
        var skippedDay = Today.AddDays(-3);
        var read = Habit.Create(new HabitCreateParams(
            HabitSchedule.Flexible, _user.Id, "Read", FrequencyUnit.Month, 31, startDate)).Value;
        for (var day = startDate; day < Today; day = day.AddDays(1))
        {
            if (day == skippedDay)
                read.SkipFlexible(day).IsSuccess.Should().BeTrue();
            else
                read.Log(day, advanceDueDate: false).IsSuccess.Should().BeTrue();
        }
        read.Log(Today, advanceDueDate: false).IsSuccess.Should().BeTrue();
        _factory.Context.Habits.Add(read);
        await _factory.Context.SaveChangesAsync();

        var withSkippedDay = await Gamification().ProcessHabitLogged(_user.Id, read.Id);

        withSkippedDay.Should().NotBeNull();
        withSkippedDay!.NewAchievementIds.Should().Contain(AchievementDefinitions.PerfectDay);
        withSkippedDay.NewAchievementIds.Should().NotContain(AchievementDefinitions.PerfectWeek);
        withSkippedDay.NewAchievementIds.Should().NotContain(AchievementDefinitions.PerfectMonth);
        EarnedIds().Should().NotContain(AchievementDefinitions.PerfectWeek);
        EarnedIds().Should().NotContain(AchievementDefinitions.PerfectMonth);

        var completedSkippedDay = read.Log(skippedDay, advanceDueDate: false);
        completedSkippedDay.IsSuccess.Should().BeTrue();
        _factory.Context.HabitLogs.Add(completedSkippedDay.Value);
        await _factory.Context.SaveChangesAsync();

        var withAllCompleted = await Gamification().ProcessHabitLogged(_user.Id, read.Id);

        withAllCompleted.Should().NotBeNull();
        withAllCompleted!.NewAchievementIds.Should().Contain([
            AchievementDefinitions.PerfectWeek,
            AchievementDefinitions.PerfectMonth
        ]);
    }

    [Fact]
    public void AchievementChecks_WithoutPreloadedCompletedDates_IgnoresSkippedFlexibleHabitRows()
    {
        var startDate = Today.AddDays(-6);
        var read = Habit.Create(new HabitCreateParams(
            HabitSchedule.Flexible, _user.Id, "Read", FrequencyUnit.Week, 7, startDate)).Value;
        for (var day = startDate; day <= Today; day = day.AddDays(1))
            read.SkipFlexible(day).IsSuccess.Should().BeTrue();

        var earned = new HashSet<string>();
        var awards = new List<(UserAchievement Entity, AchievementDefinition Definition)>();

        AchievementChecks.CheckPerfectDay([read], Today, earned, _user, awards);
        AchievementChecks.CheckPerfectWeekAndMonth([read], Today, earned, _user, awards);

        earned.Should().BeEmpty();
        awards.Should().BeEmpty();
    }

    [Theory]
    [InlineData(1, -1, false, false)]
    [InlineData(6, -1, false, false)]
    [InlineData(7, -1, true, false)]
    [InlineData(29, -1, true, false)]
    [InlineData(30, -1, true, true)]
    [InlineData(30, 3, false, false)]
    public async Task ProcessHabitLogged_DailyHabit_GivesWeekAndMonthOnlyForRealPerfectDays(
        int days, int missedDaysAgo, bool week, bool month)
    {
        var start = Today.AddDays(1 - days);
        var read = Habit.Create(new HabitCreateParams(
            HabitSchedule.Recurring, _user.Id, "Read", FrequencyUnit.Day, 1, start)).Value;
        for (var day = start; day <= Today; day = day.AddDays(1))
            if (day != Today.AddDays(-missedDaysAgo))
                read.Log(day).IsSuccess.Should().BeTrue();
        var smoke = Habit.Create(new HabitCreateParams(
            HabitSchedule.Recurring, _user.Id, "Smoke", FrequencyUnit.Day, 1, start, IsBadHabit: true)).Value;
        _factory.Context.Habits.AddRange(read, smoke);
        await _factory.Context.SaveChangesAsync();

        await Gamification().ProcessHabitLogged(_user.Id, read.Id);

        var earned = EarnedIds();
        earned.Should().Contain(AchievementDefinitions.PerfectDay);
        earned.Contains(AchievementDefinitions.PerfectWeek).Should().Be(week);
        earned.Contains(AchievementDefinitions.PerfectMonth).Should().Be(month);
    }

    [Fact]
    public async Task ProcessHabitLogged_AfterAnUnlogOfTheSameDay_DoesNotPayTheXpAgain()
    {
        var read = Habit.Create(new HabitCreateParams(
            HabitSchedule.Recurring, _user.Id, "Read", FrequencyUnit.Day, 1, Today)).Value;
        _factory.Context.Habits.Add(read);
        _factory.Context.HabitLogs.Add(read.Log(Today).Value);
        await _factory.Context.SaveChangesAsync();
        (await Gamification().ProcessHabitLogged(_user.Id, read.Id))!.XpEarned.Should().BePositive();
        var paid = _user.TotalXp;

        for (var round = 0; round < 3; round++)
        {
            read.Unlog(Today).IsSuccess.Should().BeTrue();
            await _factory.Context.SaveChangesAsync();
            _factory.Context.HabitLogs.Add(read.Log(Today).Value);
            await _factory.Context.SaveChangesAsync();
            (await Gamification().ProcessHabitLogged(_user.Id, read.Id))!.XpEarned.Should().Be(0);
        }

        _user.TotalXp.Should().Be(paid);
        _factory.Context.XpAwardLogs.Count(award => award.Source == XpAwardSource.HabitLog).Should().Be(1);
    }

    private HashSet<string> EarnedIds() =>
        _factory.Context.UserAchievements
            .Where(achievement => achievement.UserId == _user.Id)
            .Select(achievement => achievement.AchievementId)
            .ToHashSet();

    private IGamificationService Gamification() => RealGoalCompletion.CreateGamification(
        _factory.Context, new UnitOfWork(_factory.Context, new DatabaseConnectionSettings()), _dates);
}
