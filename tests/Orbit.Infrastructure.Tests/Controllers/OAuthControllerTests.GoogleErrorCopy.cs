using FluentAssertions;
using Hangfire;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using Orbit.Api.Controllers;
using Orbit.Api.OAuth;
using Orbit.Application.Auth.Commands;
using Orbit.Application.Auth.Queries;
using Orbit.Application.Auth.Services;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Tests.Controllers;

public partial class OAuthControllerTests
{
    [Fact]
    public async Task Authorize_EveryGoogleSignInError_RendersDistinctNonEmptyLocalizedMessages()
    {
        using var pipeline = CreateGoogleErrorPipeline();
        var controller = CreateGoogleErrorController(pipeline);
        foreach (var error in Enum.GetValues<GoogleSignInError>())
        {
            var wireName = error.ToWireValue();
            GoogleSignInErrorWire.Parse(wireName).Should().Be(error);
            var english = ReadRenderedError((await RenderAuthorizeAsync(controller, "en", wireName)).Content!);
            var portuguese = ReadRenderedError((await RenderAuthorizeAsync(controller, "pt-BR", wireName)).Content!);
            english.Should().NotBeNullOrWhiteSpace();
            portuguese.Should().NotBeNullOrWhiteSpace().And.NotBe(english);
        }
    }

    [Theory]
    [InlineData("en", "cancelled", "Google sign-in was cancelled. Try again or use email.")]
    [InlineData("pt-BR", "cancelled", "O acesso com o Google foi cancelado. Tente novamente ou use seu e-mail.")]
    [InlineData("en", "failed", "Google sign-in failed. Try again or use email.")]
    [InlineData("pt-BR", "failed", "Não foi possível entrar com o Google. Tente novamente ou use seu e-mail.")]
    [InlineData("en", "unavailable", "Google sign-in is unavailable. Use email instead.")]
    [InlineData("pt-BR", "unavailable", "O acesso com o Google está indisponível. Use seu e-mail.")]
    [InlineData("en", "disposable_email", "Orbit does not accept temporary email addresses. Use a permanent one.")]
    [InlineData("pt-BR", "disposable_email", "O Orbit não aceita e-mails temporários. Use um e-mail permanente.")]
    public async Task Authorize_GoogleErrorRendersLocalizedMessageAndEmailPath(string language, string error, string message)
    {
        using var pipeline = CreateGoogleErrorPipeline();
        var page = await RenderAuthorizeAsync(CreateGoogleErrorController(pipeline), language, error);
        ReadRenderedError(page.Content!).Should().Be(message);
        page.Content.Should().Contain("/oauth/send-code");
    }

    [Theory]
    [InlineData("nope")]
    [InlineData("")]
    [InlineData(null)]
    public async Task Authorize_UnknownOrMissingGoogleError_RendersNoErrorAndKeepsEmailPath(string? googleError)
    {
        GoogleSignInErrorWire.Parse(googleError).Should().BeNull();
        using var pipeline = CreateGoogleErrorPipeline();
        var page = await RenderAuthorizeAsync(CreateGoogleErrorController(pipeline), "en", googleError);
        ReadRenderedError(page.Content!).Should().BeNull();
        page.Content.Should().Contain("/oauth/send-code");
    }

    [Fact]
    public async Task SignInRedirects_EveryEmittedGoogleErrorQueryValue_ParsesToExpectedMember()
    {
        var exchange = Substitute.For<IGoogleAuthorizationCodeService>();
        var users = Substitute.For<IAuthUserStore>();
        using var pipeline = CreateGoogleErrorPipeline(exchange, users);
        var unconfigured = CreateGoogleErrorController(pipeline, new GoogleSettings { ClientId = "" });
        AssertRedirectedGoogleError(((RedirectResult)await unconfigured.GoogleStart(
            OAuthTestClient.ClientId, OAuthTestClient.RedirectUri, "client-state", "mcp-challenge", "S256")).Url!, GoogleSignInError.Unavailable);

        var controller = CreateGoogleErrorController(pipeline);
        AssertRedirectedGoogleError(await CallbackUrlAsync(controller, null, "access_denied"), GoogleSignInError.Cancelled);
        AssertRedirectedGoogleError(await CallbackUrlAsync(controller, null, "server_error"), GoogleSignInError.Failed);
        AssertRedirectedGoogleError(await CallbackUrlAsync(controller, null, null), GoogleSignInError.Failed);

        exchange.ExchangeAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Result.Failure<GoogleCodeIdentity>(ErrorMessages.GoogleCodeExchangeFailed));
        AssertRedirectedGoogleError(await CallbackUrlAsync(controller, "bad-code", null), GoogleSignInError.Failed);

        users.RefusesNewAccountAsync("person@mailinator.com", Arg.Any<CancellationToken>()).Returns(true);
        exchange.ExchangeAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new GoogleCodeIdentity("person@mailinator.com", "Person", "access", "refresh")));
        AssertRedirectedGoogleError(await CallbackUrlAsync(controller, "code", null), GoogleSignInError.DisposableEmail);

        var apple = Substitute.For<IAppleIdentityService>();
        apple.IsConfigured.Returns(true);
        apple.AuthenticateWebAsync("code", Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new AppleIdentity("subject", "person@mailinator.com", true, "apple-refresh", "web"));
        var appleSignIn = new AppleSignInFlow(Substitute.For<IGenericRepository<User>>(), users, _unitOfWork,
            Substitute.For<IAuthSessionService>(), Substitute.For<ISignupJobDispatcher>(), Substitute.For<IBackgroundJobClient>(),
            new AccountReactivation(Substitute.For<IGenericRepository<OwedSubscriptionCancellation>>()));
        var appleSettings = Options.Create(new AppleSignInSettings
        {
            KeyId = "k",
            TeamId = "t",
            PrivateKey = "k",
            NativeClientId = "n",
            WebClientId = "w",
            WebOrigin = "https://app.example.com",
            RedirectUri = "https://api.useorbit.org/api/auth/apple/callback",
            McpRedirectUri = "https://api.useorbit.org/oauth/apple/callback"
        });
        var appleFlow = new AppleAuthorizationFlow(new OAuthStateStore(_oauthDb.Context, _timeProvider), apple, appleSignIn, appleSettings, _timeProvider);
        var appleStart = (RedirectResult)await controller.AppleStart(
            appleFlow, OAuthTestClient.ClientId, OAuthTestClient.RedirectUri, "client-state", "mcp-challenge", "S256");
        await controller.AppleCallback(appleFlow, new() { State = ExtractQueryParam(appleStart.Url!, "state"), Code = "code" }, default);
        AssertRedirectedGoogleError(controller.Response.Headers.Location.ToString(), GoogleSignInError.DisposableEmail);
    }

    private Task<string> CallbackUrlAsync(OAuthController controller, string? code, string? error) =>
        controller.GoogleCallback(CreatePendingGoogleRequest().GoogleState, code, error, default)
            .ContinueWith(task => ((RedirectResult)task.Result).Url!, TaskScheduler.Default);

    private static void AssertRedirectedGoogleError(string url, GoogleSignInError expected) =>
        GoogleSignInErrorWire.Parse(ExtractQueryParam(url, "google_error")).Should().Be(expected);

    private static async Task<ContentResult> RenderAuthorizeAsync(OAuthController controller, string language, string? googleError)
    {
        controller.HttpContext.Request.Headers.AcceptLanguage = language;
        return (ContentResult)await controller.Authorize(new OAuthController.AuthorizeRequest
        {
            ClientId = OAuthTestClient.ClientId,
            RedirectUri = OAuthTestClient.RedirectUri,
            ResponseType = "code",
            State = "client-state",
            CodeChallenge = "mcp-challenge",
            CodeChallengeMethod = "S256",
            GoogleError = googleError
        });
    }

    private ServiceProvider CreateGoogleErrorPipeline(IGoogleAuthorizationCodeService? exchange = null, IAuthUserStore? users = null)
    {
        _unitOfWork.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task<Result<LoginResponse>>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task<Result<LoginResponse>>>>()(call.Arg<CancellationToken>()));
        var sessions = Substitute.For<IAuthSessionService>();
        sessions.CreateSessionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new SessionTokens("access", "refresh")));
        return RealMediator.Create(ports => ports
            .AddSingleton(_unitOfWork).AddSingleton<IGenericRepository<OAuthClient>>(new GenericRepository<OAuthClient>(_oauthDb.Context))
            .AddSingleton(exchange ?? Substitute.For<IGoogleAuthorizationCodeService>())
            .AddSingleton(users ?? Substitute.For<IAuthUserStore>()).AddSingleton(sessions)
            .AddSingleton(Substitute.For<ISignupJobDispatcher>()).AddSingleton(Substitute.For<IBackgroundJobClient>())
            .AddSingleton(Substitute.For<IGenericRepository<OwedSubscriptionCancellation>>())
            .AddSingleton<AccountReactivation>().AddSingleton<GoogleSignInFlow>());
    }

    private OAuthController CreateGoogleErrorController(ServiceProvider pipeline, GoogleSettings? settings = null) =>
        new(RealMediator.Of(pipeline), _authStore, _apiKeyRepo, _unitOfWork,
            Options.Create(settings ?? new GoogleSettings
            {
                ClientId = "test-google-client-id",
                AllowedRedirectUris = ["https://api.useorbit.org/oauth/google/callback"]
            }),
            new ConfigurationBuilder().Build(), _logger, _clientMetadata, new GenericRepository<OAuthClient>(_oauthDb.Context))
        { ControllerContext = _controller.ControllerContext };
}
