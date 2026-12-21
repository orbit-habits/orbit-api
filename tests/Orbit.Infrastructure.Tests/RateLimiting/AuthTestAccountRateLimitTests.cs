using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Orbit.Api.Controllers;
using Orbit.Api.Extensions;
using Orbit.Api.RateLimiting;
using Orbit.Application.Auth.Validators;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Infrastructure.Tests.RateLimiting;

/// <summary>
/// The web flows sign in for each test with the <c>TEST_ACCOUNTS</c> addresses, so the per-minute sign-in ceiling of
/// the <c>auth</c> policy must not count them where those addresses are read.
/// </summary>
[Collection("ProcessEnvironment")]
public sealed class AuthTestAccountRateLimitTests
{
    [Theory]
    [InlineData("Development", "web0@orbit.test", true)]
    [InlineData("Staging", "web0@orbit.test", true)]
    [InlineData("Development", "someone@example.com", false)]
    [InlineData("Production", "web0@orbit.test", false)]
    public async Task SignIn_SkipsTheAuthCeilingOnlyForATestAccountWhereTestAccountsAreRead(string environment, string email, bool skips)
    {
        var previousEnvironment = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT");
        var previousAccounts = Environment.GetEnvironmentVariable("TEST_ACCOUNTS");
        try
        {
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", environment);
            Environment.SetEnvironmentVariable("TEST_ACCOUNTS", "web0@orbit.test:424242");
            var service = Substitute.For<IDistributedRateLimitService>();
            service.TryAcquireAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(new DistributedRateLimitDecision(false, 11, 10, DateTime.UtcNow.AddMinutes(1)));
            var filter = new DistributedRateLimitFilter("auth", service, Substitute.For<IAuthSessionService>(),
                new BffClientIpResolver(Options.Create(new BffForwardingSettings())), Substitute.For<ILogger<DistributedRateLimitFilter>>());
            var http = new DefaultHttpContext();
            var arguments = new Dictionary<string, object?> { ["request"] = new AuthController.SendCodeRequest(email) };
            var context = new ActionExecutingContext(new ActionContext(http, new RouteData(), new ControllerActionDescriptor()), [], arguments, new object());
            var ran = false;

            await filter.OnActionExecutionAsync(context, () =>
            {
                ran = true;
                return Task.FromResult(new ActionExecutedContext(context, [], context.Controller));
            });

            ran.Should().Be(skips);
            if (skips)
                await service.DidNotReceive().TryAcquireAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
            else
                context.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status429TooManyRequests);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", previousEnvironment);
            Environment.SetEnvironmentVariable("TEST_ACCOUNTS", previousAccounts);
        }
    }
}
