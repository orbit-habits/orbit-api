using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Orbit.Api.Controllers;
using Orbit.Api.Middleware;
using Orbit.Api.RateLimiting;
using Orbit.Application.Common;
using Orbit.Application.Gamification;
using Orbit.Application.Gamification.Queries;
using Orbit.Application.Gamification.Services;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Tests.Persistence;

namespace Orbit.Infrastructure.Tests.Controllers;

public sealed class GamificationControllerTests : IDisposable
{
    private readonly SqliteOrbitDbContextFactory _database = new();
    private readonly OrbitDbContext _db;
    private readonly ServiceProvider _services;
    private readonly IUserDateService _userDateService;
    private readonly IUserStreakService _streakService;
    private readonly User _user;
    private readonly GamificationController _controller;
    private Guid UserId => _user.Id;

    public GamificationControllerTests()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero));
        _user = User.Create("Alex", "gamification@example.com", clock).Value;
        _user.StartTrial(DateTime.UtcNow.AddDays(7));
        _db = _database.Context;
        _db.Users.Add(_user);
        _db.SaveChanges();

        _services = new ServiceCollection()
            .AddChatTurnPipeline()
            .AddSingleton(_db)
            .AddSingleton(Options.Create(new FrontendSettings { BaseUrl = "https://app.useorbit.org" }))
            .AddScoped<IAchievementProgressService, AchievementProgressService>()
            .AddScoped<IClosedMonthRecapStore, ClosedMonthRecapStore>()
            .BuildServiceProvider();
        _userDateService = _services.GetRequiredService<IUserDateService>();
        _userDateService.GetUserTimeZoneAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(TimeZoneInfo.Utc);
        _streakService = _services.GetRequiredService<IUserStreakService>();
        _controller = new GamificationController(RealMediator.Of(_services), _userDateService);
        SetAuthenticatedUser(UserId);
    }

    public void Dispose()
    {
        _services.Dispose();
        _database.Dispose();
    }

    private void SetAuthenticatedUser(Guid userId)
    {
        var claims = new[] { new Claim(ClaimTypes.NameIdentifier, userId.ToString()) };
        _controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test")) }
        };
    }

    private Task EndTrialAsync()
    {
        _user.StartTrial(DateTime.UnixEpoch);
        return _db.SaveChangesAsync();
    }

    [Fact]
    public async Task GetProfile_Success_ReturnsOk()
    {
        _user.AddXp(150);
        await _db.SaveChangesAsync();

        var result = await _controller.GetProfile(CancellationToken.None);

        var profile = result.Should().BeOfType<OkObjectResult>().Which.Value
            .Should().BeOfType<GamificationProfileResponse>().Subject;
        profile.TotalXp.Should().Be(150);
        profile.IsPro.Should().BeTrue();
    }

    [Fact]
    public async Task GetProfile_PayGateFailure_Returns403()
    {
        await EndTrialAsync();

        var result = await _controller.GetProfile(CancellationToken.None);

        var objectResult = result.Should().BeOfType<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(403);
    }

    [Fact]
    public async Task GetAchievements_Success_ReturnsOk()
    {
        _db.UserAchievements.Add(UserAchievement.Create(UserId, AchievementDefinitions.FirstOrbit));
        await _db.SaveChangesAsync();

        var result = await _controller.GetAchievements(CancellationToken.None);

        var response = result.Should().BeOfType<OkObjectResult>().Which.Value
            .Should().BeOfType<AchievementsResponse>().Subject;
        response.Achievements.Should().ContainSingle(a => a.Id == AchievementDefinitions.FirstOrbit && a.IsEarned);
    }

    [Fact]
    public async Task GetAchievements_PayGateFailure_Returns403()
    {
        await EndTrialAsync();

        var result = await _controller.GetAchievements(CancellationToken.None);

        var objectResult = result.Should().BeOfType<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(403);
    }

    [Fact]
    public async Task GetStreakInfo_Success_ReturnsOk()
    {
        _user.SetStreakState(5, 12, new DateOnly(2026, 6, 20));
        await _db.SaveChangesAsync();

        var result = await _controller.GetStreakInfo(CancellationToken.None);

        var info = result.Should().BeOfType<OkObjectResult>().Which.Value
            .Should().BeOfType<StreakInfoResponse>().Subject;
        info.CurrentStreak.Should().Be(5);
        info.LongestStreak.Should().Be(12);
    }

    [Fact]
    public async Task GetStreakInfo_UnknownUser_ReturnsNotFound()
    {
        SetAuthenticatedUser(Guid.NewGuid());

        var result = await _controller.GetStreakInfo(CancellationToken.None);

        var failure = result.Should().BeAssignableTo<ObjectResult>().Subject;
        failure.StatusCode.Should().Be(404);
        failure.Value.Should().BeOfType<ErrorResponse>().Which.ErrorCode.Should().Be(ErrorCodes.UserNotFound);
    }

    [Fact]
    public async Task GetStreakInfo_PayGateFailure_Returns403()
    {
        await EndTrialAsync();

        var result = await _controller.GetStreakInfo(CancellationToken.None);

        var objectResult = result.Should().BeOfType<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(403);
    }

    [Fact]
    public async Task RepairStreak_Success_ReturnsOk()
    {
        var today = new DateOnly(2026, 6, 20);
        var missed = today.AddDays(-1);
        _userDateService.GetUserTodayAsync(UserId, Arg.Any<CancellationToken>()).Returns(today);
        _user.SetStreakState(7, 7, today.AddDays(-2));
        _user.AwardStreakFreezeIfEligible();
        await _db.SaveChangesAsync();
        _streakService.EvaluateRepairAsync(UserId, today, missed, Arg.Any<CancellationToken>())
            .Returns(StreakRepairEvaluation.Available(missed, new UserStreakState(8, 8, missed)));

        var result = await _controller.RepairStreak(null, CancellationToken.None);

        var info = result.Should().BeOfType<OkObjectResult>().Which.Value
            .Should().BeOfType<StreakInfoResponse>().Subject;
        info.CurrentStreak.Should().Be(8);
        info.FreezesUsedThisMonth.Should().Be(1);
        _db.StreakFreezes.Should().ContainSingle(freeze => freeze.UserId == UserId && freeze.UsedOnDate == missed);
    }

    [Fact]
    public async Task RepairStreak_Unavailable_Returns409WithStableCode()
    {
        var result = await _controller.RepairStreak(null, CancellationToken.None);

        var objectResult = result.Should().BeOfType<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        objectResult.Value.Should().BeEquivalentTo(new
        {
            Error = ErrorMessages.StreakRepairUnavailable.Message,
            ErrorCode = ErrorCodes.StreakRepairUnavailable
        });
        _db.StreakFreezes.Should().BeEmpty();
    }

    [Fact]
    public void RepairStreak_IsTheOnlyPostAndIsRateLimited()
    {
        var postActions = typeof(GamificationController).GetMethods()
            .Where(method => method.GetCustomAttributes(typeof(HttpPostAttribute), inherit: false).Length > 0)
            .ToList();

        postActions.Should().ContainSingle();
        postActions[0].Name.Should().Be(nameof(GamificationController.RepairStreak));
        postActions[0].GetCustomAttributes(typeof(DistributedRateLimitAttribute), inherit: false)
            .Should().ContainSingle();
    }

    [Fact]
    public void RepairStreakRequest_ClientSuppliedDate_IsRejected()
    {
        var deserialize = () => JsonSerializer.Deserialize<RepairStreakRequest>(
            "{\"date\":\"2026-08-21\"}");

        deserialize.Should().Throw<JsonException>();
    }

    [Fact]
    public async Task GetRecap_Success_ReturnsOk()
    {
        _userDateService.GetUserTodayAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(new DateOnly(2026, 6, 20));
        _userDateService.GetUserWeekStartDayAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(1);

        var result = await _controller.GetRecap("week", CancellationToken.None);

        var week = result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<RecapResponse>().Subject;
        week.Period.Should().Be("week");
        week.DateFrom.Should().BeNull();

        var closedYear = await _controller.GetRecap("year", CancellationToken.None, 2025);

        var year = closedYear.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<RecapResponse>().Subject;
        year.DateFrom.Should().Be(new DateOnly(2025, 1, 1));
        year.DateTo.Should().Be(new DateOnly(2025, 12, 31));
        year.ShareDeepLink.Should().EndWith("?recap=year&year=2025");
        _db.ClosedMonthRecaps.Should().ContainSingle(recap =>
            recap.DateFrom == new DateOnly(2025, 1, 1) && recap.DateTo == new DateOnly(2025, 12, 31));
    }

    [Fact]
    public async Task GetRecap_ClosedMonth_SendsCalendarBoundsAndParameters()
    {
        _userDateService.GetUserTodayAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(new DateOnly(2026, 8, 1));

        var result = await _controller.GetRecap("month", CancellationToken.None, 2026, 7);

        var recap = result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<RecapResponse>().Subject;
        recap.DateFrom.Should().Be(new DateOnly(2026, 7, 1));
        recap.DateTo.Should().Be(new DateOnly(2026, 7, 31));
        recap.ShareDeepLink.Should().EndWith("?recap=month&year=2026&month=7");
        await _userDateService.DidNotReceive()
            .GetUserWeekStartDayAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(1, 17, 23)]
    [InlineData(0, 16, 22)]
    [InlineData(0, 17, 23)]
    [InlineData(1, 16, 22)]
    public async Task GetRecap_ClosedWeek_ResolvesAnchorIndependentlyOfCurrentPreference(
        int currentWeekStartDay, int startDay, int endDay)
    {
        _userDateService.GetUserTodayAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(new DateOnly(2026, 8, 24));
        _userDateService.GetUserWeekStartDayAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(currentWeekStartDay);

        var weekStart = new DateOnly(2026, 8, startDay);
        var result = await _controller.GetRecap("week", CancellationToken.None, weekStart: weekStart);

        var recap = result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<RecapResponse>().Subject;
        recap.DateFrom.Should().Be(weekStart);
        recap.DateTo.Should().Be(new DateOnly(2026, 8, endDay));
        recap.ShareDeepLink.Should().EndWith($"?recap=week&weekStart={weekStart:O}");
        await _userDateService.DidNotReceive()
            .GetUserWeekStartDayAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(17, ErrorCodes.RecapWeekNotClosed)]
    [InlineData(18, ErrorCodes.InvalidClosedWeekParameters)]
    public async Task GetRecap_InvalidOrOpenWeek_ReturnsNamedBadRequest(
        int startDay, string errorCode)
    {
        _userDateService.GetUserTodayAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(new DateOnly(2026, 8, 23));
        _userDateService.GetUserWeekStartDayAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(1);

        var result = await _controller.GetRecap(
            "week", CancellationToken.None, weekStart: new DateOnly(2026, 8, startDay));

        var objectResult = result.Should().BeOfType<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        JsonSerializer.Serialize(objectResult.Value).Should().Contain(errorCode);
        await _streakService.DidNotReceiveWithAnyArgs().RecalculateAsync(default);
    }

    [Fact]
    public async Task GetRecap_CurrentYear_ReturnsNamedBadRequest()
    {
        _userDateService.GetUserTodayAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(new DateOnly(2026, 8, 23));

        var result = await _controller.GetRecap("year", CancellationToken.None, 2026);

        var objectResult = result.Should().BeOfType<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        JsonSerializer.Serialize(objectResult.Value).Should().Contain(ErrorCodes.RecapYearNotClosed);
        await _streakService.DidNotReceiveWithAnyArgs().RecalculateAsync(default);
    }

    [Fact]
    public async Task GetRecap_RollingMonth_KeepsThirtyDayWindow()
    {
        var today = new DateOnly(2026, 8, 22);
        _userDateService.GetUserTodayAsync(UserId, Arg.Any<CancellationToken>()).Returns(today);
        _userDateService.GetUserWeekStartDayAsync(UserId, Arg.Any<CancellationToken>()).Returns(1);
        var habit = Habit.Create(new HabitCreateParams(
            HabitSchedule.Recurring, UserId, "Walk", FrequencyUnit.Day, 1, today.AddDays(-30))).Value;
        habit.Log(today.AddDays(-30), advanceDueDate: false);
        habit.Log(today.AddDays(-29), advanceDueDate: false);
        habit.Log(today, advanceDueDate: false);
        _db.Habits.Add(habit);
        await _db.SaveChangesAsync();

        var result = await _controller.GetRecap("month", CancellationToken.None);

        var recap = result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<RecapResponse>().Subject;
        recap.DateFrom.Should().BeNull();
        recap.DateTo.Should().BeNull();
        recap.Metrics.TotalScheduled.Should().Be(30);
        recap.Metrics.TotalCompletions.Should().Be(2);
        _db.ClosedMonthRecaps.Should().BeEmpty();
    }

    [Fact]
    public async Task GetRecap_CurrentMonth_ReturnsNamedBadRequest()
    {
        _userDateService.GetUserTodayAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(new DateOnly(2026, 8, 22));

        var result = await _controller.GetRecap("month", CancellationToken.None, 2026, 8);

        var objectResult = result.Should().BeOfType<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        objectResult.Value.Should().NotBeNull();
        System.Text.Json.JsonSerializer.Serialize(objectResult.Value)
            .Should().Contain(ErrorCodes.RecapMonthNotClosed);
        await _streakService.DidNotReceiveWithAnyArgs().RecalculateAsync(default);
    }

    [Theory]
    [InlineData("month", 2026, null)]
    [InlineData("month", null, 7)]
    [InlineData("week", 2026, 7)]
    public async Task GetRecap_InvalidClosedMonthShape_ReturnsBadRequest(string period, int? year, int? month)
    {
        _userDateService.GetUserTodayAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(new DateOnly(2026, 8, 1));

        var result = await _controller.GetRecap(period, CancellationToken.None, year, month);

        result.Should().BeOfType<BadRequestObjectResult>();
        await _streakService.DidNotReceiveWithAnyArgs().RecalculateAsync(default);
    }
}
