using System.Linq.Expressions;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;
using NSubstitute;
using Orbit.Api.Controllers;
using Orbit.Api.Middleware;
using Orbit.Api.OAuth;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Infrastructure.Tests.Controllers;

public sealed class MarketingControllerTests : IDisposable
{
    private readonly User _user = User.Create("Alex", "marketing@example.com").Value;
    private readonly IMarketingUnsubscribeTokenService _tokens = Substitute.For<IMarketingUnsubscribeTokenService>();
    private readonly IGenericRepository<User> _users = Substitute.For<IGenericRepository<User>>();
    private readonly IGenericRepository<MarketingContact> _contacts = Substitute.For<IGenericRepository<MarketingContact>>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();
    private readonly ServiceProvider _services;
    private readonly MarketingController _controller;

    public MarketingControllerTests()
    {
        _user.SetMarketingConsent(true);
        _users.FindOneTrackedAsync(
            Arg.Any<Expression<Func<User, bool>>>(),
            Arg.Any<Func<IQueryable<User>, IQueryable<User>>?>(),
            Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Expression<Func<User, bool>>>().Compile()(_user) ? _user : null);
        _unitOfWork.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task>>()(call.Arg<CancellationToken>()));
        ConfigureToken(true);
        _services = RealMediator.Create(services => services
            .AddSingleton(_tokens)
            .AddSingleton(_users)
            .AddSingleton(_contacts)
            .AddSingleton(_unitOfWork));
        _controller = new MarketingController(RealMediator.Of(_services));
    }

    public void Dispose() => _services.Dispose();

    private void ConfigureToken(bool valid) =>
        _tokens.TryValidateToken("token", out Arg.Any<Guid>()).Returns(call =>
        {
            call[1] = valid ? _user.Id : Guid.Empty;
            return valid;
        });

    [Theory]
    [InlineData("en", true, "/api/marketing/unsubscribe")]
    [InlineData("pt-BR", true, "/api/marketing/unsubscribe")]
    [InlineData("en", false, "/api/marketing/unsubscribe")]
    [InlineData("pt-BR", false, "/api/marketing/unsubscribe")]
    [InlineData("en", true, "/api/marketing/unsubscribe/")]
    public async Task Unsubscribe_ThroughSecurityHeaders_AllowsOnlyMessagePageResources(
        string language, bool success, string path)
    {
        ConfigureToken(success);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddControllers();
        await using var provider = services.BuildServiceProvider();
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = path;
        context.RequestServices = provider;
        using var body = new MemoryStream();
        context.Response.Body = body;
        _controller.ControllerContext = new ControllerContext { HttpContext = context };
        var middleware = new SecurityHeadersMiddleware(async _ =>
        {
            var result = await _controller.Unsubscribe("token", language, CancellationToken.None);
            await result.ExecuteResultAsync(_controller.ControllerContext);
        });

        await middleware.InvokeAsync(context);

        context.Response.StatusCode.Should().Be(success ? 200 : 400);
        context.Response.ContentType.Should().StartWith("text/html");
        body.Position = 0;
        using var reader = new StreamReader(body);
        var html = await reader.ReadToEndAsync();
        html.Should().Contain($"<html lang=\"{language}\">")
            .And.Contain($"<style>\n{OAuthPageStyles.Css}\n</style>")
            .And.Contain(OAuthPageStyles.Mark)
            .And.Contain("href=\"/oauth/assets/geist-latin.woff2\"")
            .And.Contain("href=\"/favicon.svg\"");
        context.Response.Headers[HeaderNames.ContentSecurityPolicy].ToString().Should().Be(
            "default-src 'none'; style-src 'self' 'unsafe-inline'; font-src 'self'; img-src 'self'; frame-ancestors 'none'");
        _user.MarketingEmailConsent.Should().Be(!success);
    }

    [Theory]
    [InlineData("en", true, "You're unsubscribed", "You will no longer receive product-update emails from Orbit.")]
    [InlineData("pt-BR", true, "Inscrição cancelada", "Você não receberá mais e-mails de novidades do Orbit.")]
    [InlineData("en", false, "Invalid link", "This unsubscribe link is invalid or has expired.")]
    [InlineData("pt-BR", false, "Link inválido", "Este link para cancelar inscrição é inválido ou expirou.")]
    public async Task Unsubscribe_UsesSharedLocalizedMessagePage(
        string language, bool success, string title, string message)
    {
        ConfigureToken(success);

        var result = await _controller.Unsubscribe("token", language, CancellationToken.None);

        var content = result.Should().BeOfType<ContentResult>().Subject;
        content.ContentType.Should().Be("text/html");
        content.StatusCode.Should().Be(success ? null : 400);
        var html = content.Content!;
        html.Should().Contain($"<html lang=\"{language}\">");
        html.Should().Contain(OAuthPageStyles.Css).And.Contain(OAuthPageStyles.Mark);
        html.Should().Contain("--bg: #09090B;")
            .And.Contain("--fg-1: #F4F4F6;").And.Contain("--fg-2: #C9C9CC;");
        html.Should().Contain("--font-sans: 'Geist Sans', system-ui, sans-serif;")
            .And.Contain("/oauth/assets/geist-latin.woff2");
        html.Should().Contain("@media (prefers-color-scheme: light)")
            .And.Contain("--bg: #FAFAFA;").And.Contain("--fg-1: #1A1A1D;")
            .And.Contain("--fg-2: #424247;").And.Contain("content=\"dark light\"");
        html.Should().Contain("<main class=\"card\">");
        html.Should().NotContain("#020618").And.NotContain("#F8FAFC").And.NotContain("#90A1B9")
            .And.NotContain("gradient").And.NotContain("glow");
        var decodedHtml = System.Net.WebUtility.HtmlDecode(html);
        decodedHtml.Should().Contain($"<title>{title}</title>")
            .And.Contain($"<h1>{title}</h1>")
            .And.Contain($"<p class=\"body-line\">{message}</p>");
        _user.MarketingEmailConsent.Should().Be(!success);
    }

    [Fact]
    public async Task Unsubscribe_Success_ReturnsHtmlContent()
    {
        var result = await _controller.Unsubscribe("token", null, CancellationToken.None);

        var content = result.Should().BeOfType<ContentResult>().Subject;
        content.ContentType.Should().Be("text/html");
        _user.MarketingEmailConsent.Should().BeFalse();
        await _contacts.Received(1).AddAsync(
            Arg.Is<MarketingContact>(contact => contact.Email == _user.Email && contact.UnsubscribedAtUtc != null),
            Arg.Any<CancellationToken>());
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Unsubscribe_SuccessPortuguese_ReturnsHtmlContent()
    {
        var result = await _controller.Unsubscribe("token", "pt", CancellationToken.None);

        var content = result.Should().BeOfType<ContentResult>().Subject;
        content.ContentType.Should().Be("text/html");
        content.Content.Should().Contain("<html lang=\"pt-BR\">");
        _user.MarketingEmailConsent.Should().BeFalse();
    }

    [Fact]
    public async Task Unsubscribe_Failure_ReturnsBadRequestHtml()
    {
        var result = await _controller.Unsubscribe("bad", null, CancellationToken.None);

        var content = result.Should().BeOfType<ContentResult>().Subject;
        content.StatusCode.Should().Be(400);
        _user.MarketingEmailConsent.Should().BeTrue();
        await _unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UnsubscribeOneClick_Success_ReturnsOk()
    {
        var result = await _controller.UnsubscribeOneClick("token", CancellationToken.None);

        result.Should().BeOfType<OkResult>();
        _user.MarketingEmailConsent.Should().BeFalse();
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UnsubscribeOneClick_Failure_ReturnsBadRequest()
    {
        var result = await _controller.UnsubscribeOneClick("bad", CancellationToken.None);

        result.Should().BeOfType<BadRequestResult>();
        _user.MarketingEmailConsent.Should().BeTrue();
        await _unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }
}
