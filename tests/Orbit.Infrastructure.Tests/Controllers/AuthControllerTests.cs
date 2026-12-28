using Hangfire;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Orbit.Application.Auth.Services;
using Orbit.Tests.Shared;
using System.Security.Claims;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Orbit.Api.Controllers;
using Orbit.Api.RateLimiting;
using Orbit.Application.Auth.Commands;
using Orbit.Application.Auth.Models;
using Orbit.Application.Auth.Queries;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Entities;
using Orbit.Domain.Models;

namespace Orbit.Infrastructure.Tests.Controllers;

public partial class AuthControllerTests : IDisposable
{
    private const string Email = "test@example.com";
    private const string Nonce = "nonce-of-sixteen-chars";
    private static readonly string RefreshToken = new('A', 128);
    private readonly IAuthUserStore _userStore = Substitute.For<IAuthUserStore>();
    private readonly IUnitOfWork _work = Substitute.For<IUnitOfWork>();
    private readonly IAuthSessionService _sessions = Substitute.For<IAuthSessionService>();
    private readonly IBackgroundJobClient _jobs = Substitute.For<IBackgroundJobClient>();
    private readonly ISignupJobDispatcher _signupJobs = Substitute.For<ISignupJobDispatcher>();
    private readonly IGenericRepository<User> _users = Substitute.For<IGenericRepository<User>>();
    private readonly IAppleIdentityService _apple = Substitute.For<IAppleIdentityService>();
    private readonly IOAuthStateStore _states = Substitute.For<IOAuthStateStore>();
    private readonly IDesktopHandoffStore _handoffs = Substitute.For<IDesktopHandoffStore>();
    private readonly IGoogleAuthorizationCodeService _google = Substitute.For<IGoogleAuthorizationCodeService>();
    private readonly ChallengeTestDatabase _challenges = new();
    private readonly User _account = User.Create("Name", Email).Value;
    private readonly ServiceProvider _services;
    private readonly IMediator _mediator;
    private readonly IAgentAuditService _auditService = Substitute.For<IAgentAuditService>();
    private readonly ILogger<AuthController> _logger = Substitute.For<ILogger<AuthController>>();
    private readonly AuthController _controller;
    private static readonly Guid UserId = Guid.NewGuid();

    public AuthControllerTests()
    {
        RunTransactions<LoginResponse>();
        RunTransactions<DateTime>();
        _apple.IsConfigured.Returns(true);
        _states.Take(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTime>()).Returns((string?)null);
        _sessions.RevokeAllSessionsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Result.Success());
        _userStore.UpsertAsync(Arg.Any<User>(), Arg.Any<CancellationToken>()).Returns(call => call.Arg<User>());
        _sessions.CreateSessionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new SessionTokens("token", "refresh")));
        _services = RealMediator.Create(ports => ports
            .AddSingleton(_userStore).AddSingleton(_work).AddSingleton(_sessions).AddSingleton(_jobs)
            .AddSingleton(_signupJobs).AddSingleton(_users).AddSingleton(_apple).AddSingleton(_states)
            .AddSingleton(_handoffs).AddSingleton(_google)
            .AddSingleton(_challenges.Store()).AddSingleton(ChallengeTestDatabase.Environment())
            .AddSingleton(Substitute.For<IGenericRepository<ApiKey>>())
            .AddSingleton(Substitute.For<IGenericRepository<OwedSubscriptionCancellation>>())
            .AddSingleton(Options.Create(new AppleSignInSettings { WebClientId = "web-client", WebOrigin = "https://app.example.com" }))
            .AddSingleton(Options.Create(new DesktopAuthOptions()))
            .AddSingleton(TimeProvider.System)
            .AddSingleton<AccountReactivation>().AddSingleton<AppleSignInFlow>().AddSingleton<AppleAuthorizationFlow>()
            .AddSingleton<GoogleSignInFlow>().AddSingleton<EmailChallengeService>());
        _mediator = RealMediator.Of(_services);
        _controller = new AuthController(_mediator, _auditService, _logger);
        var claims = new[] { new Claim(ClaimTypes.NameIdentifier, UserId.ToString()) };
        var identity = new ClaimsIdentity(claims, "Test");
        var principal = new ClaimsPrincipal(identity);
        _controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = principal }
        };
    }

    public void Dispose() => _services.Dispose();

    private void RunTransactions<T>() =>
        _work.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task<Result<T>>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task<Result<T>>>>()(call.Arg<CancellationToken>()));

    private void KnowTheAccount() => _users.GetByIdAsync(UserId, Arg.Any<CancellationToken>()).Returns(_account);

    private void SeedCode(string key = "verify:" + Email) => _challenges.Seed(key, "123456");

    [Theory]
    [InlineData(nameof(AuthController.AppleNative))]
    [InlineData(nameof(AuthController.AppleStart))]
    [InlineData(nameof(AuthController.AppleCallback))]
    [InlineData(nameof(AuthController.AppleHandoff))]
    public void AppleRoutes_AreAnonymousAndRateLimited(string methodName)
    {
        var method = typeof(AuthController).GetMethod(methodName)!;
        method.GetCustomAttribute<AllowAnonymousAttribute>().Should().NotBeNull();
        method.GetCustomAttribute<DistributedRateLimitAttribute>().Should().NotBeNull();
    }

    [Fact]
    public async Task AppleNative_InvalidIdentity_ReturnsUnauthorized()
    {
        _apple.AuthenticateNativeAsync("forged", "code", Nonce, Arg.Any<CancellationToken>())
            .Returns(Task.FromException<AppleIdentity>(new AppleVerificationException()));
        var result = await _controller.AppleNative(new("forged", "code", Nonce), default);
        ((ObjectResult)result).StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
    }

    [Fact]
    public async Task AppleCallback_RedirectsWithSeeOtherAndNoCookieDependency()
    {
        _states.Take("state", "apple-authorization", Arg.Any<DateTime>()).Returns(System.Text.Json.JsonSerializer.Serialize(
            new AppleAuthorizationRequest("client-state", Nonce, "en", null, "https://api.example.com/apple")));
        _states.Put(Arg.Any<string>(), "apple-handoff", Arg.Any<string>(), Arg.Any<DateTime>(), Arg.Any<int?>()).Returns(true);
        _apple.AuthenticateWebAsync("code", Nonce, "https://api.example.com/apple", Arg.Any<CancellationToken>())
            .Returns(new AppleIdentity("subject", Email, true, "apple-refresh", "web-client"));
        var result = await _controller.AppleCallback(new() { State = "state", Code = "code" }, default);
        ((StatusCodeResult)result).StatusCode.Should().Be(StatusCodes.Status303SeeOther);
        _controller.Response.Headers.Location.ToString().Should()
            .StartWith("https://app.example.com/auth-callback#provider=apple&handoff=").And.EndWith("&state=client-state");
        _controller.Response.Headers.SetCookie.Should().BeEmpty();
    }

    [Fact]
    public async Task AppleHandoff_Replay_ReturnsUnauthorized()
    {
        var handoff = System.Text.Json.JsonSerializer.Serialize(new AppleHandoff("state", new(UserId, "access", "Apple", Email)));
        _states.Take("used-handoff", "apple-handoff", Arg.Any<DateTime>()).Returns(handoff, (string?)null);
        (await _controller.AppleHandoff(new("used-handoff", "state"), default)).Should().BeOfType<OkObjectResult>();
        var result = await _controller.AppleHandoff(new("used-handoff", "state"), default);
        ((ObjectResult)result).StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
    }

    [Theory]
    [InlineData("absent")]
    [InlineData("expired")]
    [InlineData("wrong")]
    [InlineData("throttled")]
    public async Task VerifyCode_AnonymousFailure_IsIdenticalRegardlessOfRegistration(string mode)
    {
        var responses = new List<(int? Status, string Body, string Headers)>();
        foreach (var exists in new[] { true, false })
        {
            _userStore.UpsertAsync(Arg.Any<User>(), Arg.Any<CancellationToken>())
                .Returns(call => exists ? _account : call.Arg<User>());
            _challenges.Clear();
            if (mode != "absent")
                _challenges.Seed("verify:person@example.com", "123456", expired: mode == "expired");
            if (mode == "throttled")
                _challenges.SetAttempts("verify:person@example.com", 10);

            var result = (await _controller.VerifyCode(new AuthController.VerifyCodeRequest(
                "person@example.com", "999999"), CancellationToken.None)).Should().BeOfType<ObjectResult>().Subject;
            var body = System.Text.Json.JsonSerializer.Serialize(result.Value, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
            responses.Add((result.StatusCode, body, string.Join(";", _controller.Response.Headers)));
        }

        responses[0].Should().Be(responses[1]);
        responses[0].Status.Should().Be(401);
        responses[0].Body.Should().Contain("\"error\"").And.Contain("\"errorCode\"");
        _userStore.ReceivedCalls().Should().BeEmpty();
        _work.ReceivedCalls().Should().BeEmpty();
        _sessions.ReceivedCalls().Should().BeEmpty();
        _jobs.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task SendCode_Success_ReturnsOk()
    {
        var request = new AuthController.SendCodeRequest(Email);
        var result = await _controller.SendCode(request, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        _challenges.HasCode("verify:" + Email).Should().BeTrue();
    }

    [Fact]
    public async Task SendCode_AfterTenWrongCodesInTheHour_SendsNoEmailAndNamesTheTimeLeft()
    {
        _challenges.Seed("verify:person@example.com", "123456", issuedAtUtc: DateTime.UtcNow.AddMinutes(-5));
        _challenges.SetAttempts("verify:person@example.com", 10);

        var result = (await _controller.SendCode(new AuthController.SendCodeRequest("person@example.com"), CancellationToken.None))
            .Should().BeOfType<ObjectResult>().Subject;
        var body = System.Text.Json.JsonSerializer.SerializeToElement(result.Value);

        result.StatusCode.Should().Be(400);
        body.GetProperty("errorCode").GetString().Should().Be("TOO_MANY_ATTEMPTS");
        body.GetProperty("retryAfterSeconds").GetInt32().Should().BeInRange(54 * 60, 55 * 60);
        _jobs.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task VerifyCode_WrongCode_NamesTheTriesLeftOfTheCode()
    {
        _challenges.Seed("verify:person@example.com", "123456");

        var result = (await _controller.VerifyCode(new AuthController.VerifyCodeRequest("person@example.com", "999999"), CancellationToken.None))
            .Should().BeOfType<ObjectResult>().Subject;
        var body = System.Text.Json.JsonSerializer.SerializeToElement(result.Value);

        body.GetProperty("errorCode").GetString().Should().Be("INVALID_VERIFICATION_CODE");
        body.GetProperty("attemptsLeft").GetInt32().Should().Be(2);
        body.TryGetProperty("retryAfterSeconds", out _).Should().BeFalse();
    }

    [Fact]
    public async Task SendCode_Failure_ReturnsBadRequest()
    {
        _userStore.RefusesNewAccountAsync(Email, Arg.Any<CancellationToken>()).Returns(true);

        var request = new AuthController.SendCodeRequest("test@example.com");
        var result = await _controller.SendCode(request, CancellationToken.None);

        result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(400);
    }

    [Fact]
    public async Task VerifyCode_Success_ReturnsOk()
    {
        SeedCode();

        var request = new AuthController.VerifyCodeRequest("test@example.com", "123456");
        var result = await _controller.VerifyCode(request, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<LoginResponse>()
            .Which.Email.Should().Be(Email);
    }

    [Fact]
    public async Task VerifyCode_Failure_ReturnsUnauthorizedWithErrorCode()
    {
        SeedCode();

        var request = new AuthController.VerifyCodeRequest("test@example.com", "000000");
        var result = await _controller.VerifyCode(request, CancellationToken.None);

        var objectResult = result.Should().BeOfType<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(401);
        objectResult.Value.Should().BeEquivalentTo(new
        {
            Error = ErrorMessages.InvalidVerificationCode.Message,
            ErrorCode = ErrorMessages.InvalidVerificationCode.Code
        });
    }

    [Fact]
    public async Task GoogleCodeAuth_RetriesTheSignInWithoutExchangingTheCodeAgain()
    {
        _google.ExchangeAsync("code", "verifier", "https://app.test/callback", Arg.Any<CancellationToken>())
            .Returns(Result.Success(new GoogleCodeIdentity(Email, "Name", null, null)));
        _work.SaveChangesAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromException<int>(new DbUpdateConcurrencyException()), Task.FromResult(1));

        var result = await _controller.GoogleCodeAuth(
            new AuthController.GoogleCodeAuthRequest("code", "verifier", "https://app.test/callback", ReferralCode: "friend"),
            CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<LoginResponse>()
            .Which.Token.Should().Be("token");
        await _google.Received(1).ExchangeAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _work.Received(2).SaveChangesAsync(Arg.Any<CancellationToken>());
        _signupJobs.Received(1).Dispatch(Arg.Any<Guid>(), true, "en", "friend");
    }

    [Fact]
    public async Task GoogleCodeAuth_PersistentConflict_ExchangesTheCodeOnce()
    {
        _google.ExchangeAsync("code", "verifier", "https://app.test/callback", Arg.Any<CancellationToken>())
            .Returns(Result.Success(new GoogleCodeIdentity(Email, "Name", null, null)));
        _work.SaveChangesAsync(Arg.Any<CancellationToken>()).Returns(Task.FromException<int>(new DbUpdateConcurrencyException()));

        var act = () => _controller.GoogleCodeAuth(
            new AuthController.GoogleCodeAuthRequest("code", "verifier", "https://app.test/callback"), CancellationToken.None);

        await act.Should().ThrowAsync<DbUpdateConcurrencyException>();
        await _google.Received(1).ExchangeAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GoogleCodeAuth_FailureReturnsSpecificErrorCode()
    {
        _google.ExchangeAsync("code", "verifier", "https://evil.test", Arg.Any<CancellationToken>())
            .Returns(Result.Failure<GoogleCodeIdentity>(ErrorMessages.GoogleRedirectUriNotAllowed));

        var result = await _controller.GoogleCodeAuth(
            new AuthController.GoogleCodeAuthRequest("code", "verifier", "https://evil.test"), CancellationToken.None);

        var objectResult = result.Should().BeOfType<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(401);
        objectResult.Value.Should().BeEquivalentTo(new
        {
            Error = ErrorMessages.GoogleRedirectUriNotAllowed.Message,
            ErrorCode = ErrorCodes.GoogleRedirectUriNotAllowed
        });
    }

    [Theory]
    [InlineData(nameof(AuthController.GoogleCodeAuth), "google/code")]
    [InlineData(nameof(AuthController.GoogleCodeAuthOperation), "operations/google/code")]
    public void GoogleCodeRoutes_MatchGoogleAuthProtection(string actionName, string route)
    {
        var method = typeof(AuthController).GetMethod(actionName)!;
        method.GetCustomAttribute<HttpPostAttribute>()!.Template.Should().Be(route);
        method.GetCustomAttribute<AllowAnonymousAttribute>().Should().NotBeNull();
        method.GetCustomAttribute<DistributedRateLimitAttribute>().Should().NotBeNull();
        method.GetCustomAttribute<RequireBotProtectionAttribute>().Should().BeNull();
    }

    [Fact]
    public async Task RequestDeletion_Success_ReturnsOk()
    {
        KnowTheAccount();

        var result = await _controller.RequestDeletion(CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        _challenges.HasCode("delete:" + Email).Should().BeTrue();
    }

    [Fact]
    public async Task RequestDeletion_UnknownAccount_ReturnsNotFound()
    {
        var result = await _controller.RequestDeletion(CancellationToken.None);

        result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(404);
    }

    [Fact]
    public async Task ConfirmDeletion_Success_ReturnsOk()
    {
        KnowTheAccount();
        SeedCode("delete:" + Email);

        var request = new AuthController.ConfirmDeletionRequest("123456");
        var result = await _controller.ConfirmDeletion(request, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        _account.IsDeactivated.Should().BeTrue();
    }

    [Fact]
    public async Task ConfirmDeletion_Failure_ReturnsBadRequest()
    {
        KnowTheAccount();
        SeedCode("delete:" + Email);

        var request = new AuthController.ConfirmDeletionRequest("000000");
        var result = await _controller.ConfirmDeletion(request, CancellationToken.None);

        result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(400);
        _account.IsDeactivated.Should().BeFalse();
    }

    [Fact]
    public async Task Refresh_Success_ReturnsOk()
    {
        _sessions.RefreshSessionAsync(RefreshToken, Arg.Any<CancellationToken>())
            .Returns(Result.Success(new SessionTokens("token", "rotated")));

        var request = new AuthController.RefreshSessionRequest(RefreshToken);
        var result = await _controller.Refresh(request, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<RefreshSessionResponse>()
            .Which.RefreshToken.Should().Be("rotated");
    }

    [Fact]
    public async Task Refresh_Failure_ReturnsUnauthorized()
    {
        _sessions.RefreshSessionAsync(RefreshToken, Arg.Any<CancellationToken>())
            .Returns(Result.Failure<SessionTokens>("Invalid refresh token"));

        var request = new AuthController.RefreshSessionRequest(RefreshToken);
        var result = await _controller.Refresh(request, CancellationToken.None);

        result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(401);
    }

    [Fact]
    public async Task Refresh_LostRace_ReturnsConflictSoTheClientTriesAgain()
    {
        _sessions.RefreshSessionAsync(RefreshToken, Arg.Any<CancellationToken>())
            .Returns(Result.Failure<SessionTokens>(ErrorMessages.ConcurrentUpdateConflict));

        var request = new AuthController.RefreshSessionRequest(RefreshToken);
        var result = await _controller.Refresh(request, CancellationToken.None);

        result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(409);
    }

    [Fact]
    public async Task Logout_Success_ReturnsOk()
    {
        _sessions.RevokeSessionAsync(RefreshToken, Arg.Any<CancellationToken>()).Returns(Result.Success());

        var request = new AuthController.LogoutSessionRequest(RefreshToken);
        var result = await _controller.Logout(request, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task Logout_Failure_ReturnsUnauthorized()
    {
        _sessions.RevokeSessionAsync(RefreshToken, Arg.Any<CancellationToken>()).Returns(Result.Failure("Invalid refresh token"));

        var request = new AuthController.LogoutSessionRequest(RefreshToken);
        var result = await _controller.Logout(request, CancellationToken.None);

        result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(401);
    }

    [Theory]
    [InlineData(nameof(AuthController.SendCode), true)]
    [InlineData(nameof(AuthController.VerifyCode), true)]
    [InlineData(nameof(AuthController.GoogleCodeAuth), true)]
    [InlineData(nameof(AuthController.GoogleCodeAuthOperation), true)]
    [InlineData(nameof(AuthController.Refresh), true)]
    [InlineData(nameof(AuthController.Logout), true)]
    [InlineData(nameof(AuthController.LogoutAll), false)]
    [InlineData(nameof(AuthController.RequestDeletion), false)]
    [InlineData(nameof(AuthController.ConfirmDeletion), false)]
    public void AuthActions_HaveExpectedAnonymityContract(string actionName, bool shouldAllowAnonymous)
    {
        var method = typeof(AuthController).GetMethod(actionName);
        method.Should().NotBeNull();

        var allowAnonymous = method!.GetCustomAttribute<AllowAnonymousAttribute>(inherit: true);
        var authorize = method.GetCustomAttribute<AuthorizeAttribute>(inherit: true);

        if (shouldAllowAnonymous)
        {
            allowAnonymous.Should().NotBeNull($"{actionName} is a pre-login route and must be reachable without a session");
            authorize.Should().BeNull($"{actionName} must not require authentication");
        }
        else
        {
            authorize.Should().NotBeNull($"{actionName} operates on the current user and must require authentication");
            allowAnonymous.Should().BeNull($"{actionName} must not be reachable anonymously");
        }
    }

    [Fact]
    public async Task SendCodeOperation_Success_ReturnsOkAndRecordsAudit()
    {
        var request = new AuthController.SendCodeOperationRequest("test@example.com");
        var result = await _controller.SendCodeOperation(request, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        await _auditService.Received(1).RecordAsync(Arg.Any<AgentAuditEntry>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SendCodeOperation_Failure_ReturnsBadRequestAndRecordsAudit()
    {
        _userStore.RefusesNewAccountAsync(Email, Arg.Any<CancellationToken>()).Returns(true);

        var request = new AuthController.SendCodeOperationRequest("test@example.com");
        var result = await _controller.SendCodeOperation(request, CancellationToken.None);

        result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(400);
        await _auditService.Received(1).RecordAsync(Arg.Any<AgentAuditEntry>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task VerifyCodeOperation_Success_ReturnsOk()
    {
        SeedCode();

        var request = new AuthController.VerifyCodeOperationRequest("test@example.com", "123456");
        var result = await _controller.VerifyCodeOperation(request, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        await _auditService.Received(1).RecordAsync(Arg.Any<AgentAuditEntry>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task VerifyCodeOperation_Failure_ReturnsUnauthorized()
    {
        SeedCode();

        var request = new AuthController.VerifyCodeOperationRequest("test@example.com", "000000");
        var result = await _controller.VerifyCodeOperation(request, CancellationToken.None);

        result.Should().BeOfType<UnauthorizedObjectResult>();
    }

    [Fact]
    public async Task RefreshOperation_Success_ReturnsOk()
    {
        _sessions.RefreshSessionAsync(RefreshToken, Arg.Any<CancellationToken>())
            .Returns(Result.Success(new SessionTokens("token", "rotated")));

        var request = new AuthController.RefreshSessionOperationRequest(RefreshToken);
        var result = await _controller.RefreshOperation(request, CancellationToken.None);

        var value = result.Should().BeOfType<OkObjectResult>().Which.Value;
        System.Text.Json.JsonSerializer.Serialize(value).Should().Contain("\"refresh_token\":\"rotated\"");
    }

    [Fact]
    public async Task RefreshOperation_Failure_ReturnsUnauthorized()
    {
        _sessions.RefreshSessionAsync(RefreshToken, Arg.Any<CancellationToken>())
            .Returns(Result.Failure<SessionTokens>("Invalid refresh token"));

        var request = new AuthController.RefreshSessionOperationRequest(RefreshToken);
        var result = await _controller.RefreshOperation(request, CancellationToken.None);

        result.Should().BeOfType<UnauthorizedObjectResult>();
    }

    [Fact]
    public async Task RefreshOperation_LostRace_ReturnsConflict()
    {
        _sessions.RefreshSessionAsync(RefreshToken, Arg.Any<CancellationToken>())
            .Returns(Result.Failure<SessionTokens>(ErrorMessages.ConcurrentUpdateConflict));

        var request = new AuthController.RefreshSessionOperationRequest(RefreshToken);
        var result = await _controller.RefreshOperation(request, CancellationToken.None);

        result.Should().BeOfType<ConflictObjectResult>();
    }

    [Fact]
    public async Task LogoutOperation_Success_ReturnsOk()
    {
        _sessions.RevokeSessionAsync(RefreshToken, Arg.Any<CancellationToken>()).Returns(Result.Success());

        var request = new AuthController.LogoutSessionOperationRequest(RefreshToken);
        var result = await _controller.LogoutOperation(request, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task LogoutOperation_Failure_ReturnsUnauthorized()
    {
        _sessions.RevokeSessionAsync(RefreshToken, Arg.Any<CancellationToken>()).Returns(Result.Failure("Invalid refresh token"));

        var request = new AuthController.LogoutSessionOperationRequest(RefreshToken);
        var result = await _controller.LogoutOperation(request, CancellationToken.None);

        result.Should().BeOfType<UnauthorizedObjectResult>();
    }

    [Fact]
    public async Task SendCode_Success_LogDoesNotLeakEmail()
    {
        var (controller, logger) = BuildWithCapturingLogger();

        await controller.SendCode(new AuthController.SendCodeRequest("pii-user@example.com"), CancellationToken.None);

        logger.Entries.Should().NotBeEmpty();
        logger.Entries.Should().OnlyContain(entry => !entry.Contains("pii-user@example.com"));
    }

    [Fact]
    public async Task VerifyCode_Success_LogsUserIdInsteadOfEmail()
    {
        SeedCode("verify:pii-user@example.com");
        var (controller, logger) = BuildWithCapturingLogger();

        var result = await controller.VerifyCode(
            new AuthController.VerifyCodeRequest("pii-user@example.com", "123456"), CancellationToken.None);
        var userId = result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<LoginResponse>().Which.UserId;

        var loginLog = logger.Entries.Should().ContainSingle(entry => entry.Contains("logged in via code")).Subject;
        loginLog.Should().NotContain("pii-user@example.com");
        loginLog.Should().Contain(userId.ToString());
    }

    private (AuthController Controller, CollectingLogger<AuthController> Logger) BuildWithCapturingLogger()
    {
        var logger = new CollectingLogger<AuthController>();
        var controller = new AuthController(_mediator, _auditService, logger)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        return (controller, logger);
    }

    private sealed class CollectingLogger<T> : ILogger<T>
    {
        public List<string> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add(formatter(state, exception));
    }
}
