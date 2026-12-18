using System.Security.Claims;
using FluentAssertions;
using FluentValidation;
using Hangfire;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Orbit.Api.Controllers;
using Orbit.Application.Marketing.Commands;
using Orbit.Application.FeatureFlags;
using Orbit.Application.FeatureFlags.Commands;
using Orbit.Application.FeatureFlags.Queries;
using Orbit.Application.Common;
using Microsoft.AspNetCore.Authorization;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Infrastructure.Tests.Controllers;

public sealed class AdminControllerTests : IDisposable
{
    private readonly IFeatureFlagManagementService _flags = Substitute.For<IFeatureFlagManagementService>();
    private readonly IGenericRepository<User> _users = Substitute.For<IGenericRepository<User>>();
    private readonly IGenericRepository<MarketingContact> _contacts = Substitute.For<IGenericRepository<MarketingContact>>();
    private readonly IGenericRepository<MarketingDelivery> _deliveries = Substitute.For<IGenericRepository<MarketingDelivery>>();
    private readonly ServiceProvider _services;
    private readonly ILogger<AdminController> _logger = Substitute.For<ILogger<AdminController>>();
    private readonly AdminController _controller;
    private static readonly Guid UserId = Guid.NewGuid();

    public AdminControllerTests()
    {
        _services = RealMediator.Create(services => services
            .AddSingleton(_flags)
            .AddSingleton(_users)
            .AddSingleton(_contacts)
            .AddSingleton(_deliveries)
            .AddSingleton(Substitute.For<IBackgroundJobClient>())
            .AddSingleton(Substitute.For<IMarketingUnsubscribeTokenService>())
            .AddSingleton(Options.Create(new MarketingSettings()))
            .AddSingleton(TimeProvider.System));
        _controller = new AdminController(RealMediator.Of(_services), _logger);
        var claims = new[] { new Claim(ClaimTypes.NameIdentifier, UserId.ToString()) };
        var identity = new ClaimsIdentity(claims, "Test");
        var principal = new ClaimsPrincipal(identity);
        _controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = principal }
        };
    }

    public void Dispose() => _services.Dispose();

    [Theory]
    [InlineData(FeatureFlagActions.Create)]
    [InlineData(FeatureFlagActions.EnableForAccounts)]
    [InlineData(FeatureFlagActions.DisableForAccounts)]
    [InlineData(FeatureFlagActions.EnableForEveryone)]
    [InlineData(FeatureFlagActions.DisableForEveryone)]
    public async Task ManageFeatureFlags_ForwardsActionAndIdentity(string action)
    {
        _flags.ManageAsync(Arg.Any<ManageFeatureFlagsCommand>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new AdminFeatureFlag("flag", "Description", false, null, [])));

        var result = await _controller.ManageFeatureFlags(new(action, "flag", ["account@example.com"], "Description"), CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        await _flags.Received(1).ManageAsync(Arg.Is<ManageFeatureFlagsCommand>(command => command.AdminId == UserId && command.Action == action && command.Key == "flag"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ListFeatureFlags_UsesSameQueryForGetAndPost()
    {
        _flags.ListAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(Result.Success<IReadOnlyList<AdminFeatureFlag>>([]));
        (await _controller.ListFeatureFlags(CancellationToken.None)).Should().BeOfType<OkObjectResult>();
        (await _controller.ManageFeatureFlags(new("list"), CancellationToken.None)).Should().BeOfType<OkObjectResult>();
        await _flags.Received(2).ListAsync(UserId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public void FeatureFlags_RequireLiveAdminPolicyOnController()
    {
        typeof(AdminController).GetCustomAttributes(typeof(AuthorizeAttribute), true)
            .Cast<AuthorizeAttribute>().Should().Contain(attribute => attribute.Policy == AdminPolicy.Name);
    }

    [Theory]
    [InlineData(FeatureFlagActions.NotFound, 404)]
    [InlineData(FeatureFlagActions.AlreadyExists, 409)]
    [InlineData(FeatureFlagActions.UnknownAccounts, 400)]
    [InlineData(ErrorCodes.NoPermission, 403)]
    public async Task ManageFeatureFlags_MapsFailures(string code, int status)
    {
        _flags.ManageAsync(Arg.Any<ManageFeatureFlagsCommand>(), Arg.Any<CancellationToken>())
            .Returns(Result.Failure<AdminFeatureFlag>(error: "Failure", errorCode: code));
        var result = (ObjectResult)await _controller.ManageFeatureFlags(new("create", "flag", null, "Description"), CancellationToken.None);
        result.StatusCode.Should().Be(status);
    }

    private static AdminController.BroadcastRequest NewRequest() =>
        new("Subject", "Assunto", "<p>en</p>", "<p>pt</p>", null);

    [Fact]
    public async Task SendMarketingBroadcast_NoRecipients_ReturnsAcceptedWithZeroRecipients()
    {
        _users.FindIgnoringFiltersAsync(default!, default, default).ReturnsForAnyArgs(Array.Empty<User>());
        _contacts.FindAsync(default!, default, default).ReturnsForAnyArgs(Array.Empty<MarketingContact>());

        var result = await _controller.SendMarketingBroadcast(NewRequest(), CancellationToken.None);

        var accepted = result.Should().BeOfType<AcceptedResult>().Subject;
        accepted.Value.Should().BeEquivalentTo(new { recipientCount = 0, test = false });
        await _deliveries.DidNotReceiveWithAnyArgs().AddAsync(default!, default);
    }

    [Fact]
    public async Task SendMarketingBroadcast_EmptySubject_IsRejectedByValidationBeforeAnyRecipientRead()
    {
        var request = new AdminController.BroadcastRequest("", "Assunto", "<p>en</p>", "<p>pt</p>", null);

        var act = () => _controller.SendMarketingBroadcast(request, CancellationToken.None);

        await act.Should().ThrowAsync<ValidationException>();
        await _users.DidNotReceiveWithAnyArgs().FindIgnoringFiltersAsync(default!, default, default);
    }
}
