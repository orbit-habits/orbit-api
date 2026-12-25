using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using Orbit.Api.Controllers;
using Orbit.Application.Auth.Commands;
using Orbit.Application.Auth.Queries;
using Orbit.Application.Auth.Services;
using Orbit.Application.Common;
using Orbit.Domain.Common;

namespace Orbit.Infrastructure.Tests.Controllers;

public partial class AuthControllerTests
{
    [Fact]
    public async Task AppleNative_VerifiedLogin_ReturnsSessionWithoutCaching()
    {
        _apple.AuthenticateNativeAsync("identity", "code", Nonce, Arg.Any<CancellationToken>())
            .Returns(new AppleIdentity("subject", "apple@example.com", true, "apple-refresh", "native-client"));
        ((OkObjectResult)await _controller.AppleNative(new("identity", "code", Nonce), default)).Value
            .Should().BeOfType<LoginResponse>().Which.Email.Should().Be("apple@example.com");
        _controller.Response.Headers.CacheControl.ToString().Should().Be("no-store");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AppleStart_ConfiguredOrDisabled_ReturnsAvailability(bool configured)
    {
        _apple.IsConfigured.Returns(configured);
        _states.Put(Arg.Any<string>(), "apple-authorization", Arg.Any<string>(), Arg.Any<DateTime>(), Arg.Any<int?>()).Returns(true);
        var result = await _controller.AppleStart(new("state-of-sixteen-chars"), default);
        if (!configured)
            ((StatusCodeResult)result).StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        else
            ((AuthController.AppleStartResponse)((OkObjectResult)result).Value!).AuthorizationUrl.Should()
                .StartWith("https://appleid.apple.com/auth/authorize?").And.Contain("client_id=web-client");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AppleCallback_MissingCodeOrAppleError_ReturnsToSignInWithoutReadingTheState(bool appleError)
    {
        var result = await _controller.AppleCallback(new() { State = "state", Code = appleError ? "code" : null, Error = appleError ? "access_denied" : null }, default);
        ShouldReturnToSignIn(result);
        _states.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task AppleCallback_InvalidOrExpiredServerState_ReturnsToSignInWithoutASession()
    {
        ShouldReturnToSignIn(await _controller.AppleCallback(new() { State = "unknown", Code = "code" }, default));
        await _sessions.DidNotReceiveWithAnyArgs().CreateSessionAsync(default, default!, default);
    }

    [Fact]
    public async Task AppleCallback_AppleSignInIsOff_AnswersUnauthorized()
    {
        _apple.IsConfigured.Returns(false);
        var result = await _controller.AppleCallback(new() { State = "state", Error = "user_cancelled_authorize" }, default);
        result.Should().BeOfType<UnauthorizedResult>();
        _controller.Response.Headers.Location.Should().BeEmpty();
    }

    private void ShouldReturnToSignIn(IActionResult result)
    {
        ((StatusCodeResult)result).StatusCode.Should().Be(StatusCodes.Status303SeeOther);
        _controller.Response.Headers.Location.ToString().Should().Be("https://app.example.com/login?appleError=1");
    }

    [Fact]
    public async Task AppleHandoff_Valid_ReturnsSession()
    {
        var login = new LoginResponse(UserId, "access", "Apple", "apple@example.com");
        _states.Take("handoff", "apple-handoff", Arg.Any<DateTime>())
            .Returns(System.Text.Json.JsonSerializer.Serialize(new AppleHandoff("state", login)));
        ((OkObjectResult)await _controller.AppleHandoff(new("handoff", "state"), default)).Value.Should().Be(login);
    }
}
