using System.Security.Claims;
using FluentAssertions;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Orbit.Api.Controllers;
using Orbit.Application.Gamification;
using Orbit.Application.Gamification.Commands;
using Orbit.Domain.Interfaces;

namespace Orbit.Infrastructure.Tests.Controllers;

public sealed class AchievementsControllerTests : IDisposable
{
    private readonly IGamificationService _gamification = Substitute.For<IGamificationService>();
    private readonly ServiceProvider _services;
    private readonly AchievementsController _controller;
    private static readonly Guid UserId = Guid.NewGuid();

    public AchievementsControllerTests()
    {
        _services = RealMediator.Create(services => services.AddSingleton(_gamification));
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
    public async Task ReportEvent_KnownEvent_GrantsItsAchievementAndReturnsIt()
    {
        _gamification.TryGrantAchievementsAsync(UserId, Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns([AchievementDefinitions.ShowOff]);

        var body = new AchievementsController.ReportEventBody(AchievementEventMap.CardShared);
        var result = await _controller.ReportEvent(body, CancellationToken.None);

        var response = result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<ReportEventResponse>().Subject;
        response.Granted.Should().ContainSingle().Which.Id.Should().Be(AchievementDefinitions.ShowOff);
        await _gamification.Received(1).TryGrantAchievementsAsync(
            UserId, Arg.Is<IReadOnlyList<string>>(ids => ids.SequenceEqual(new[] { AchievementDefinitions.ShowOff })), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("")]
    [InlineData("not_a_client_event")]
    public async Task ReportEvent_UnknownEvent_IsRejectedByValidationBeforeAnyGrant(string eventKey)
    {
        var act = () => _controller.ReportEvent(new AchievementsController.ReportEventBody(eventKey), CancellationToken.None);

        await act.Should().ThrowAsync<ValidationException>();
        await _gamification.DidNotReceiveWithAnyArgs().TryGrantAchievementsAsync(default, default!, default);
    }
}
