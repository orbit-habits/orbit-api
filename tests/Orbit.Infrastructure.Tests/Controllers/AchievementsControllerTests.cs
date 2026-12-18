using System.Linq.Expressions;
using System.Security.Claims;
using FluentAssertions;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Hangfire;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Orbit.Api.Controllers;
using Orbit.Application.Gamification;
using Orbit.Application.Gamification.Commands;
using Orbit.Application.Gamification.Services;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Infrastructure.Tests.Controllers;

public sealed class AchievementsControllerTests : IDisposable
{
    private readonly User _user = User.Create("Alex", "alex@example.com").Value;
    private readonly IGenericRepository<User> _users = Substitute.For<IGenericRepository<User>>();
    private readonly IGenericRepository<UserAchievement> _achievements = Substitute.For<IGenericRepository<UserAchievement>>();
    private readonly IGenericRepository<Notification> _notifications = Substitute.For<IGenericRepository<Notification>>();
    private readonly IGenericRepository<XpAwardLog> _xpAwards = Substitute.For<IGenericRepository<XpAwardLog>>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();
    private readonly ServiceProvider _services;
    private readonly AchievementsController _controller;
    private Guid UserId => _user.Id;

    public AchievementsControllerTests()
    {
        _users.FindOneTrackedAsync(Arg.Any<Expression<Func<User, bool>>>(), Arg.Any<Func<IQueryable<User>, IQueryable<User>>?>(), Arg.Any<CancellationToken>())
            .Returns(_user);
        _achievements.FindAsync(Arg.Any<Expression<Func<UserAchievement, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(Array.Empty<UserAchievement>());
        _services = RealMediator.Create(services => services
            .AddSingleton(_users)
            .AddSingleton(_achievements)
            .AddSingleton(_notifications)
            .AddSingleton(_xpAwards)
            .AddSingleton(Substitute.For<IGenericRepository<Habit>>())
            .AddSingleton(Substitute.For<IGenericRepository<HabitLog>>())
            .AddSingleton(Substitute.For<IGenericRepository<Goal>>())
            .AddSingleton(Substitute.For<IFoundingAchievementReader>())
            .AddSingleton(Substitute.For<IUserDateService>())
            .AddSingleton(Substitute.For<IFeatureFlagService>())
            .AddSingleton(Substitute.For<IBackgroundJobClient>())
            .AddSingleton(_unitOfWork)
            .AddSingleton<GamificationRepositories>()
            .AddSingleton<IXpAwarder, XpAwarder>()
            .AddSingleton<HabitScheduleSnapshotStore>()
            .AddSingleton<IGamificationService, GamificationService>());
        _controller = new AchievementsController(RealMediator.Of(_services));
        var claims = new[] { new Claim(ClaimTypes.NameIdentifier, UserId.ToString()) };
        var identity = new ClaimsIdentity(claims, "Test");
        var principal = new ClaimsPrincipal(identity);
        _controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = principal }
        };
    }

    public void Dispose() => _services.Dispose();

    [Fact]
    public async Task ReportEvent_KnownEvent_PersistsTheGrantAndReturnsIt()
    {
        var body = new AchievementsController.ReportEventBody(AchievementEventMap.CardShared);
        var result = await _controller.ReportEvent(body, CancellationToken.None);

        var response = result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<ReportEventResponse>().Subject;
        response.Granted.Should().ContainSingle().Which.Id.Should().Be(AchievementDefinitions.ShowOff);
        await _achievements.Received(1).AddAsync(
            Arg.Is<UserAchievement>(earned => earned.UserId == UserId && earned.AchievementId == AchievementDefinitions.ShowOff),
            Arg.Any<CancellationToken>());
        await _unitOfWork.Received().SaveChangesAsync(Arg.Any<CancellationToken>());
        _user.TotalXp.Should().Be(AchievementDefinitions.GetById(AchievementDefinitions.ShowOff)!.XpReward);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not_a_client_event")]
    public async Task ReportEvent_UnknownEvent_IsRejectedByValidationBeforeAnyGrant(string eventKey)
    {
        var act = () => _controller.ReportEvent(new AchievementsController.ReportEventBody(eventKey), CancellationToken.None);

        await act.Should().ThrowAsync<ValidationException>();
        await _achievements.DidNotReceiveWithAnyArgs().AddAsync(default!, default);
    }
}
