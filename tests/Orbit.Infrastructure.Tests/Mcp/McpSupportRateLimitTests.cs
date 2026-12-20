using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Orbit.Domain.Common;
using Orbit.Api.Idempotency;
using Orbit.Api.Mcp;
using Orbit.Api.Mcp.Tools;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Services;
using Orbit.Infrastructure.Tests.Controllers;
using Orbit.Infrastructure.Tests.Persistence;

namespace Orbit.Infrastructure.Tests.Mcp;

/// <summary>
/// An MCP mutation runs inside the transaction of its replay key, and the rate limiter opens its own. Only a
/// relational database shows whether the support permit is taken, so each case runs on one, down to the email port.
/// </summary>
public sealed class McpSupportRateLimitTests : IDisposable
{
    private readonly SqliteOrbitDbContextFactory _factory = new();
    private readonly MemoryCache _flagCache = new(new MemoryCacheOptions());
    private readonly IEmailService _email = Substitute.For<IEmailService>();
    private readonly User _user = User.Create("Alex", "alex@example.com").Value;
    private readonly ServiceProvider _provider;
    private readonly ServiceProvider _auditServices;
    private readonly PendingAgentOperationStore _store;
    private readonly AgentOperationExecutor _executor;
    private readonly SupportTools _mcp;
    private int _requestNumber;

    public McpSupportRateLimitTests()
    {
        var db = _factory.Context;
        db.Users.Add(_user);
        db.SaveChanges();
        var accessor = Substitute.For<IHttpContextAccessor>();
        accessor.HttpContext.Returns(_ =>
        {
            var context = new DefaultHttpContext { User = Principal() };
            context.Request.Headers["Idempotency-Key"] = $"support-{_requestNumber}";
            return context;
        });

        var runner = Substitute.For<IAgentMutationRunner>();
        runner.ExecuteAsync(Arg.Any<AgentExecuteOperationRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => _executor!.ExecuteAsync(call.Arg<AgentExecuteOperationRequest>(), call.Arg<CancellationToken>()));
        var work = new UnitOfWork(db, new DatabaseConnectionSettings());
        _provider = RealMediator.Create(services => services
            .AddSingleton<IUnitOfWork>(work)
            .AddSingleton<IIdempotencyContext>(new HttpIdempotencyContext(accessor))
            .AddSingleton<IIdempotencyStore>(new IdempotencyStore(db))
            .AddSingleton<IGenericRepository<User>>(new GenericRepository<User>(db))
            .AddSingleton(_email)
            .AddSingleton(runner));
        var tool = new SendSupportRequestTool(RealMediator.Of(_provider),
            new DistributedRateLimitService(db, TimeProvider.System));
        var registry = new AiToolRegistry([tool]);
        var catalog = new AgentCatalogService([tool]);
        _store = new PendingAgentOperationStore(db, Options.Create(new AgentPlatformSettings()));
        var stepUp = Substitute.For<IAgentStepUpAuthorizationBridge>();
        stepUp.GetRequiredConfirmationAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((AgentConfirmationRequirement?)null);
        var policy = new AgentPolicyEvaluator(db, catalog, _store, stepUp,
            new FeatureFlagService(db, _flagCache, Substitute.For<IHostEnvironment>(), new ConfigurationBuilder().Build()));
        var previewer = Substitute.For<IPendingOperationChangePreviewer>();
        previewer.PreviewAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<JsonElement>(), Arg.Any<CancellationToken>())
            .Returns(call => Result.Success(AgentArgumentPreview.Build(call.Arg<string>(), call.Arg<JsonElement>(), null, default)));
        _auditServices = new ServiceCollection().AddScoped(_ => _factory.CreateContext()).BuildServiceProvider();
        _executor = new AgentOperationExecutor(catalog, policy,
            new AgentAuditService(_auditServices.GetRequiredService<IServiceScopeFactory>()), new AgentTargetOwnershipService(db),
            stepUp, registry, previewer, _store, work, NullLogger<AgentOperationExecutor>.Instance);
        _mcp = new SupportTools(new McpExecutorBridge(new IdempotentAgentOperationExecutor(
            _provider.GetRequiredService<ISender>(), _executor, catalog, registry)));
    }

    public void Dispose()
    {
        _provider.Dispose();
        _auditServices.Dispose();
        _flagCache.Dispose();
        _factory.Dispose();
    }

    [Fact]
    public async Task McpSendSupportRequest_FourthCallInAnHour_IsRefusedAndSendsNoEmail()
    {
        var results = new List<(bool IsError, string Text)>();
        for (_requestNumber = 1; _requestNumber <= 4; _requestNumber++)
        {
            var result = await _mcp.SendSupportRequest(Principal(), $"Help {_requestNumber}", "Need support");
            results.Add((result.IsError == true, result.AsText()));
        }

        results.Take(3).Should().OnlyContain(result => !result.IsError);
        results[3].IsError.Should().BeTrue();
        results[3].Text.Should().Contain(ErrorMessages.TooManyRequests.Message);
        await AssertThreeEmailsAndPermitsAsync();
    }

    [Fact]
    public async Task ApprovedChatSendSupportRequest_FourthApprovalInAnHour_IsRefusedAndSendsNoEmail()
    {
        var results = new List<AgentOperationResult>();
        for (var attempt = 1; attempt <= 4; attempt++)
        {
            var request = new AgentExecuteOperationRequest(_user.Id, "send_support_request",
                JsonSerializer.SerializeToElement(new { subject = $"Help {attempt}", message = "Need support" }),
                AgentExecutionSurface.Chat, AgentAuthMethod.Jwt);
            var held = await _executor.ExecuteAsync(request);
            var confirmation = _store.Confirm(_user.Id, held.PendingOperation!.Id);
            results.Add((await _executor.ExecuteAsync(request with { ConfirmationToken = confirmation!.ConfirmationToken })).Operation);
        }

        results.Take(3).Should().OnlyContain(result => result.Status == AgentOperationStatus.Succeeded);
        results[3].Status.Should().Be(AgentOperationStatus.Failed);
        results[3].ErrorCode.Should().Be(ErrorCodes.RateLimited);
        await AssertThreeEmailsAndPermitsAsync();
    }

    private ClaimsPrincipal Principal() =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, _user.Id.ToString())], "Bearer"));

    private async Task AssertThreeEmailsAndPermitsAsync()
    {
        await _email.Received(3).SendSupportEmailAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        (await _factory.Context.DistributedRateLimitBuckets.AsNoTracking().SingleAsync(bucket => bucket.PolicyName == "support"))
            .Count.Should().Be(3);
    }
}
