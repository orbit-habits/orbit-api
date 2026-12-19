using System.Reflection;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using Orbit.Api.Controllers;
using Orbit.Api.Middleware;
using Orbit.Api.RateLimiting;
using Orbit.Application.Auth.Commands;
using Orbit.Application.Auth.Queries;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;

namespace Orbit.Infrastructure.Tests.Controllers;

public partial class AuthControllerTests
{
    private const string Redirect = "org.useorbit.desktop://auth/callback";
    private static readonly string Code = new('a', 64);
    private static readonly string Challenge = new('c', 43);

    [Fact]
    public void DesktopHandoff_RequiresAuthentication_ExchangeIsAnonymous_BothUseAuthLimiter()
    {
        var create = typeof(AuthController).GetMethod(nameof(AuthController.CreateDesktopHandoff))!;
        var exchange = typeof(AuthController).GetMethod(nameof(AuthController.ExchangeDesktopHandoff))!;

        create.GetCustomAttribute<AuthorizeAttribute>().Should().NotBeNull();
        create.GetCustomAttribute<AllowAnonymousAttribute>().Should().BeNull();
        exchange.GetCustomAttribute<AllowAnonymousAttribute>().Should().NotBeNull();
        foreach (var method in new[] { create, exchange })
            method.CustomAttributes.Single(attribute => attribute.AttributeType == typeof(DistributedRateLimitAttribute))
                .ConstructorArguments[0].Value.Should().Be("auth");
    }

    [Fact]
    public async Task DesktopHandoff_UsesAuthenticatedAccountAndReturnsOnlyCodeAndLifetime()
    {
        KnowTheAccount();

        var result = await _controller.CreateDesktopHandoff(new("state", Challenge, "S256", Redirect), default);

        var response = ((OkObjectResult)result).Value.Should().BeOfType<DesktopHandoffResponse>().Subject;
        response.ExpiresIn.Should().Be(60);
        response.Code.Should().HaveLength(64);
        await _handoffs.Received(1).AddAsync(Arg.Is<DesktopHandoff>(handoff => handoff.UserId == UserId
            && handoff.State == "state" && handoff.CodeHash != response.Code), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DesktopExchange_ReturnsExistingLoginPayload()
    {
        KnowTheAccount();
        _handoffs.ConsumeAsync(Arg.Any<string>(), "state", Arg.Any<string>(), Redirect, Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(UserId);

        var result = await _controller.ExchangeDesktopHandoff(new(Code, "state", Challenge, Redirect), default);

        var login = ((OkObjectResult)result).Value.Should().BeOfType<LoginResponse>().Subject;
        (login.UserId, login.Token, login.RefreshToken).Should().Be((_account.Id, "token", "refresh"));
    }

    [Fact]
    public async Task DesktopExchange_RejectedBinding_ReturnsGenericUnauthorized()
    {
        var result = (ObjectResult)await _controller.ExchangeDesktopHandoff(new(Code, "state", Challenge, Redirect), default);

        result.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
        result.Value.Should().BeOfType<ErrorResponse>().Which.Error.Should().Be(DesktopHandoff.InvalidHandoff);
    }
}
