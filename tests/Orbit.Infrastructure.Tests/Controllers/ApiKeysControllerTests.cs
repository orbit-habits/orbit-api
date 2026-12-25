using System.Linq.Expressions;
using System.Reflection;
using System.Security.Claims;
using FluentAssertions;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Orbit.Api.Controllers;
using Orbit.Application.ApiKeys.Commands;
using Orbit.Application.ApiKeys.Jobs;
using Orbit.Application.ApiKeys.Queries;
using Orbit.Application.ApiKeys.Services;
using Orbit.Application.Auth.Services;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Infrastructure.Tests.Controllers;

public sealed class ApiKeysControllerTests : IDisposable
{
    private readonly User _user = User.Create("Person", "keys@example.com").Value;
    private readonly IGenericRepository<ApiKey> _keys = Substitute.For<IGenericRepository<ApiKey>>();
    private readonly IEmailChallengeStore _challenges = Substitute.For<IEmailChallengeStore>();
    private readonly IAppConfigService _config = Substitute.For<IAppConfigService>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();
    private readonly IBackgroundJobClient _jobs = Substitute.For<IBackgroundJobClient>();
    private readonly ServiceProvider _services;
    private readonly ApiKeysController _controller;
    private Guid UserId => _user.Id;

    public ApiKeysControllerTests()
    {
        var users = Substitute.For<IGenericRepository<User>>();
        users.GetByIdAsync(UserId, Arg.Any<CancellationToken>()).Returns(_user);
        _config.GetAsync(AppConfigKeys.MaxActiveApiKeys, 5, Arg.Any<CancellationToken>()).Returns(5);
        _unitOfWork.ExecuteInTransactionAsync(
                Arg.Any<Func<CancellationToken, Task<Result<CreateApiKeyResponse>>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task<Result<CreateApiKeyResponse>>>>()(call.Arg<CancellationToken>()));
        _services = RealMediator.Create(ports => ports
            .AddSingleton(users)
            .AddSingleton(_keys)
            .AddSingleton(_config)
            .AddSingleton(_unitOfWork)
            .AddSingleton(_jobs)
            .AddSingleton(_challenges)
            .AddSingleton(Substitute.For<IGenericRepository<Habit>>())
            .AddSingleton(Substitute.For<IUserDateService>())
            .AddSingleton(Substitute.For<IFeatureFlagService>())
            .AddSingleton<IPayGateService, PayGateService>()
            .AddSingleton<EmailChallengeService>()
            .AddSingleton<ApiKeyManagementAuthorization>());
        _controller = new ApiKeysController(RealMediator.Of(_services), Substitute.For<ILogger<ApiKeysController>>());
        var claims = new[] { new Claim(ClaimTypes.NameIdentifier, UserId.ToString()) };
        var identity = new ClaimsIdentity(claims, "Test");
        var principal = new ClaimsPrincipal(identity);
        _controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = principal }
        };
    }

    public void Dispose() => _services.Dispose();

    private void RequireStepUp() => _config
        .GetAsync(AppConfigKeys.RequireApiKeyCreationStepUp, false, Arg.Any<CancellationToken>()).Returns(true);

    private void EndTrial() => _user.StartTrial(DateTime.UtcNow.AddDays(-1));

    private ApiKey StoreKey()
    {
        var key = ApiKey.Create(UserId, "Stored Key").Value.Entity;
        _keys.FindAsync(Arg.Any<Expression<Func<ApiKey, bool>>>(), Arg.Any<CancellationToken>()).Returns([key]);
        _keys.FindTrackedAsync(Arg.Any<Expression<Func<ApiKey, bool>>>(), Arg.Any<CancellationToken>()).Returns([key]);
        return key;
    }

    [Fact]
    public async Task CreateApiKey_Success_ReturnsCreated()
    {
        var request = new ApiKeysController.CreateApiKeyRequest("Test Key");
        var result = await _controller.CreateApiKey(request, CancellationToken.None);

        var created = result.Should().BeOfType<CreatedResult>().Which.Value.Should().BeOfType<CreateApiKeyResponse>().Subject;
        created.Name.Should().Be("Test Key");
        await _keys.Received(1).AddAsync(
            Arg.Is<ApiKey>(key => key.Id == created.Id && key.UserId == UserId), Arg.Any<CancellationToken>());
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CreateApiKey_PayGateFailure_Returns403()
    {
        EndTrial();

        var request = new ApiKeysController.CreateApiKeyRequest("Test Key");
        var result = await _controller.CreateApiKey(request, CancellationToken.None);

        var objectResult = result.Should().BeOfType<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(403);
        await _keys.DidNotReceive().AddAsync(Arg.Any<ApiKey>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CreateApiKey_Failure_ReturnsBadRequest()
    {
        _keys.CountAsync(Arg.Any<Expression<Func<ApiKey, bool>>>(), Arg.Any<CancellationToken>()).Returns(5);

        var request = new ApiKeysController.CreateApiKeyRequest("Test Key");
        var result = await _controller.CreateApiKey(request, CancellationToken.None);

        result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(400);
        await _keys.DidNotReceive().AddAsync(Arg.Any<ApiKey>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CreateApiKey_ChallengeRequired_ReturnsTypedPreconditionFailure()
    {
        RequireStepUp();

        var result = await _controller.CreateApiKey(
            new ApiKeysController.CreateApiKeyRequest("Test Key"),
            CancellationToken.None);

        var objectResult = result.Should().BeOfType<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(StatusCodes.Status428PreconditionRequired);
        objectResult.Value.Should().BeEquivalentTo(new
        {
            Error = ErrorMessages.ApiKeyCreationChallengeRequired.Message,
            ErrorCode = ErrorCodes.ApiKeyCreationChallengeRequired,
        });
    }

    [Fact]
    public async Task RequestCreationChallenge_Success_ReturnsOk()
    {
        _challenges.IssueAsync(EmailChallengeOperation.ApiKeyManagement, _user.Email,
                cancellationToken: Arg.Any<CancellationToken>())
            .Returns(Result.Success("123456"));

        var result = await _controller.RequestCreationChallenge(CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        _jobs.Received(1).Create(
            Arg.Is<Job>(job => job.Type == typeof(SendApiKeyCreationCodeEmailJob)
                && job.Args.SequenceEqual(new object[] { _user.Email, "123456", "en" })),
            Arg.Any<IState>());
    }

    [Fact]
    public async Task ConfirmCreationChallenge_ValidCode_ReturnsOk()
    {
        var lifetime = TimeSpan.FromMinutes(3);
        _challenges.ConfirmAsync(EmailChallengeOperation.ApiKeyManagement, _user.Email, "123456",
                cancellationToken: Arg.Any<CancellationToken>())
            .Returns(Result.Success(new EmailChallengeConfirmation(lifetime)));

        var result = await _controller.ConfirmCreationChallenge(
            new ApiKeysController.ConfirmApiKeyCreationChallengeRequest("123456"),
            CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        await _challenges.Received(1).AuthorizeOnceAsync(EmailChallengeOperation.ApiKeyManagement, UserId, lifetime);
    }

    [Fact]
    public async Task GetApiKeys_Success_ReturnsOk()
    {
        var key = StoreKey();

        var result = await _controller.GetApiKeys(CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>().Which.Value
            .Should().BeAssignableTo<IReadOnlyList<ApiKeyResponse>>()
            .Which.Should().ContainSingle(item => item.Id == key.Id);
    }

    [Fact]
    public async Task GetApiKeys_Failure_ReturnsForbiddenWithoutAProPlan()
    {
        EndTrial();

        var result = await _controller.GetApiKeys(CancellationToken.None);

        result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(403);
    }

    [Fact]
    public async Task RevokeApiKey_Success_ReturnsNoContent()
    {
        var key = StoreKey();

        var result = await _controller.RevokeApiKey(key.Id, CancellationToken.None);

        result.Should().BeOfType<NoContentResult>();
        key.IsRevoked.Should().BeTrue();
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RevokeApiKey_NotFound_ReturnsNotFound()
    {
        _keys.FindTrackedAsync(Arg.Any<Expression<Func<ApiKey, bool>>>(), Arg.Any<CancellationToken>()).Returns([]);

        var result = await _controller.RevokeApiKey(Guid.NewGuid(), CancellationToken.None);

        result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(404);
    }

    private static IReadOnlyList<int> DeclaredStatuses(string actionName) =>
        typeof(ApiKeysController)
            .GetMethod(actionName)!
            .GetCustomAttributes<ProducesResponseTypeAttribute>()
            .Select(attribute => attribute.StatusCode)
            .ToList();

    [Fact]
    public void RevokeApiKey_DeclaresTheStepUpAndPayGateStatusesItReturns()
    {
        var declared = DeclaredStatuses(nameof(ApiKeysController.RevokeApiKey));

        declared.Should().Contain(StatusCodes.Status428PreconditionRequired);
        declared.Should().Contain(StatusCodes.Status403Forbidden);
    }

    [Fact]
    public void GetApiKeys_DeclaresTheStepUpAndPayGateStatusesItReturns()
    {
        var declared = DeclaredStatuses(nameof(ApiKeysController.GetApiKeys));

        declared.Should().Contain(StatusCodes.Status403Forbidden);
        declared.Should().Contain(StatusCodes.Status428PreconditionRequired);
    }

    [Fact]
    public async Task GetApiKeys_StepUpRequired_Returns428()
    {
        RequireStepUp();

        var result = await _controller.GetApiKeys(CancellationToken.None);

        result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(428);
    }

    [Fact]
    public async Task RevokeApiKey_StepUpRequired_Returns428()
    {
        RequireStepUp();
        var key = StoreKey();

        var result = await _controller.RevokeApiKey(key.Id, CancellationToken.None);

        result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(428);
        key.IsRevoked.Should().BeFalse();
    }
}
