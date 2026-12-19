using System.Text.Json;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Orbit.Api.Controllers;
using Orbit.Api.OAuth;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Tests.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Orbit.Tests.Shared;

namespace Orbit.Infrastructure.Tests.Controllers;

public partial class OAuthClientSecurityTests : IDisposable
{
    private const string RedirectUri = "https://claude.ai/api/mcp/auth_callback";
    private readonly SqliteOrbitDbContextFactory _db = new();
    private const string SignInKey = "verify:user@example.com";
    private readonly ChallengeTestDatabase _challenges = new();
    private readonly IGoogleAuthorizationCodeService _google = Substitute.For<IGoogleAuthorizationCodeService>();
    private readonly ServiceProvider _services;
    private readonly OAuthController _controller;
    private readonly OAuthAuthorizationStore _store;

    public OAuthClientSecurityTests()
    {
        _store = new OAuthAuthorizationStore(new OAuthStateStore(_db.Context, TimeProvider.System), TimeProvider.System);
        _challenges.Seed(SignInKey, "123456");
        _services = OAuthTestClient.Pipeline(_db.Context, new UnitOfWork(_db.Context, new DatabaseConnectionSettings()), _challenges, _google);
        _controller = new OAuthController(_services.GetRequiredService<IMediator>(), _store,
            Substitute.For<IGenericRepository<ApiKey>>(), new UnitOfWork(_db.Context, new DatabaseConnectionSettings()),
            Options.Create(new GoogleSettings()), new ConfigurationBuilder().Build(),
            NullLogger<OAuthController>.Instance, Substitute.For<IOAuthClientMetadataService>(), new GenericRepository<OAuthClient>(_db.Context))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
    }

    [Theory]
    [InlineData(RedirectUri)]
    [InlineData("https://claude.ai/anything")]
    public async Task Authorize_UnknownClient_FailsClosed(string redirectUri)
    {
        var result = await _controller.Authorize(new OAuthController.AuthorizeRequest
        {
            ClientId = "x",
            RedirectUri = redirectUri,
            State = "state",
            ResponseType = "code",
            CodeChallenge = "challenge",
            CodeChallengeMethod = "S256"
        });
        OAuthTestClient.ErrorPage(result);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConsentPost_MissingBrowserCookie_DoesNotConsumeTicket(bool cancel)
    {
        var ticket = _store.CreatePendingConsent(new ConsentEntry(Guid.NewGuid(), "challenge", RedirectUri,
            "client", "state", null, "en", ClientName: "Claude"));
        var result = cancel ? (await _controller.CancelConsent(ticket)) : (await _controller.GrantConsent(ticket, "requested"));
        Error(result).Should().Be("invalid_request");
        _store.ReadPendingConsent(ticket)!.IsConsumed.Should().BeFalse();
    }

    private static string? Error(IActionResult result) =>
        JsonSerializer.SerializeToElement(result.Should().BeOfType<BadRequestObjectResult>().Subject.Value)
            .GetProperty("error").GetString();

    public void Dispose()
    {
        _services.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }
}
