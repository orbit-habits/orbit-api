using System.Linq.Expressions;
using System.Text.Json;
using FluentAssertions;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Orbit.Application.Behaviors;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Application.Profile.Commands;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Orbit.Application.Tests.Chat.Tools;

public sealed class SetProactiveAiToolTests
{
    [Fact]
    public void Schema_RequiresBooleanEnabled()
    {
        using var services = Services(Substitute.For<IGenericRepository<User>>(), Substitute.For<IUnitOfWork>());
        var tool = new SetProactiveAiTool(services.GetRequiredService<IMediator>());
        var schema = JsonSerializer.SerializeToElement(tool.GetParameterSchema());

        schema.GetProperty("properties").GetProperty("enabled").GetProperty("type")
            .GetString().Should().Be("boolean");
        schema.GetProperty("required").EnumerateArray().Select(value => value.GetString())
            .Should().Equal("enabled");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Execute_ProUser_DispatchesCommandAndSavesSetting(bool enabled)
    {
        var user = User.Create("Person", "person@example.com").Value;
        user.GrantLifetimePro();
        user.SetProactiveAiEnabled(!enabled);
        var repository = UserRepository(user);
        var unitOfWork = Substitute.For<IUnitOfWork>();
        using var services = Services(repository, unitOfWork);
        var tool = new SetProactiveAiTool(services.GetRequiredService<IMediator>());
        using var cancellation = new CancellationTokenSource();

        var result = await tool.ExecuteAsync(Arguments(enabled), user.Id, cancellation.Token);

        result.Success.Should().BeTrue();
        user.ProactiveAiEnabled.Should().Be(enabled);
        result.EntityId.Should().Be(user.Id.ToString());
        JsonSerializer.SerializeToElement(result.Payload).GetProperty("enabled").GetBoolean()
            .Should().Be(enabled);
        await unitOfWork.Received(1).SaveChangesAsync(cancellation.Token);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Execute_FreeUser_ReturnsSamePayGateFailureAsCommand(bool enabled)
    {
        var user = User.Create("Person", "person@example.com").Value;
        user.StartTrial(DateTime.UtcNow.AddDays(-1));
        user.HasProAccess.Should().BeFalse();
        user.SetProactiveAiEnabled(!enabled);
        var repository = UserRepository(user);
        var unitOfWork = Substitute.For<IUnitOfWork>();
        using var services = Services(repository, unitOfWork);
        var mediator = services.GetRequiredService<IMediator>();
        var expected = await mediator.Send(new SetProactiveAiEnabledCommand(user.Id, enabled));
        var tool = new SetProactiveAiTool(mediator);

        var result = await tool.ExecuteAsync(Arguments(enabled), user.Id, CancellationToken.None);

        expected.ErrorCode.Should().Be(Result.PayGateErrorCode);
        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be(expected.ErrorCode);
        result.Error.Should().Be(expected.Error);
        user.ProactiveAiEnabled.Should().Be(!enabled);
        await unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
        await repository.DidNotReceive().FindOneTrackedAsync(
            Arg.Any<Expression<Func<User, bool>>>(),
            Arg.Any<Func<IQueryable<User>, IQueryable<User>>?>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"enabled\":null}")]
    [InlineData("{\"enabled\":\"false\"}")]
    [InlineData("{\"enabled\":0}")]
    public async Task InvalidEnabled_IsRejectedWithoutDispatch(string json)
    {
        var repository = Substitute.For<IGenericRepository<User>>();
        var unitOfWork = Substitute.For<IUnitOfWork>();
        using var services = Services(repository, unitOfWork);
        var tool = new SetProactiveAiTool(services.GetRequiredService<IMediator>());
        var arguments = JsonSerializer.Deserialize<JsonElement>(json);

        var result = await tool.ExecuteAsync(arguments, Guid.NewGuid(), CancellationToken.None);
        var check = await tool.CheckArgumentsAsync(arguments, Guid.NewGuid(), CancellationToken.None);

        result.Success.Should().BeFalse();
        check.IsFailure.Should().BeTrue();
        repository.ReceivedCalls().Should().BeEmpty();
        unitOfWork.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CheckArguments_ValidBoolean_DoesNotMutate(bool enabled)
    {
        var user = User.Create("Person", "person@example.com").Value;
        var unitOfWork = Substitute.For<IUnitOfWork>();
        using var services = Services(UserRepository(user), unitOfWork);
        var tool = new SetProactiveAiTool(services.GetRequiredService<IMediator>());

        var result = await tool.CheckArgumentsAsync(Arguments(enabled), user.Id, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        user.ProactiveAiEnabled.Should().BeTrue();
        await unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Execute_UnknownUser_PropagatesCommandFailure()
    {
        var repository = Substitute.For<IGenericRepository<User>>();
        var unitOfWork = Substitute.For<IUnitOfWork>();
        using var services = Services(repository, unitOfWork);
        var tool = new SetProactiveAiTool(services.GetRequiredService<IMediator>());

        var result = await tool.ExecuteAsync(Arguments(false), Guid.NewGuid(), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be(ErrorMessages.UserNotFound.Message);
        await unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfirmedOperationStoredUnderThePreviousToolName_RunsToCompletion(bool enabled)
    {
        var user = User.Create("Person", "person@example.com").Value;
        user.GrantLifetimePro();
        user.SetProactiveAiEnabled(!enabled);
        var unitOfWork = Substitute.For<IUnitOfWork>();
        unitOfWork.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task<AgentExecuteOperationResponse>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task<AgentExecuteOperationResponse>>>(0)(call.ArgAt<CancellationToken>(1)));
        unitOfWork.ExecuteInSavepointAsync(Arg.Any<Func<CancellationToken, Task<AgentExecuteOperationResponse>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task<AgentExecuteOperationResponse>>>(0)(call.ArgAt<CancellationToken>(1)));
        using var services = Services(UserRepository(user), unitOfWork);
        var mediator = services.GetRequiredService<IMediator>();
        IAiTool[] tools = [new SetProactiveAiTool(mediator), new SetProactiveAiPreviousNameTool(mediator)];
        var catalog = new AgentCatalogService(tools);
        var operation = catalog.GetOperation("set_proactive_astra")!;
        var arguments = Arguments(enabled);
        var registry = new AiToolRegistry(tools);
        var previewer = new PendingOperationChangePreviewer(Substitute.For<IGenericRepository<Habit>>(),
            Substitute.For<IGenericRepository<Goal>>(), Substitute.For<IGenericRepository<Tag>>(),
            Substitute.For<IUserDateService>(), registry);
        var approved = (await previewer.PreviewAsync(user.Id, "set_proactive_astra", arguments, CancellationToken.None)).Value!;
        var store = Substitute.For<IPendingAgentOperationStore>();
        store.GetConfirmedExecutionAsync(user.Id, operation.CapabilityId,
                AgentOperationFingerprint.Compute(operation.Id, arguments.GetRawText()), "stored-token", Arg.Any<CancellationToken>())
            .Returns(new PendingAgentOperationExecution(Guid.NewGuid(), operation.CapabilityId, "set_proactive_astra",
                arguments, AgentExecutionSurface.Chat, AgentConfirmationRequirement.FreshConfirmation,
                approved.PreviewFingerprint));
        store.RecordExecutionAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<AgentOperationResult>()).Returns(true);
        var policy = Substitute.For<IAgentPolicyEvaluator>();
        policy.EvaluateAsync(Arg.Any<AgentPolicyEvaluationContext>()).Returns(call => new AgentPolicyDecision(
            AgentPolicyDecisionStatus.Allowed, catalog.GetCapability(call.Arg<AgentPolicyEvaluationContext>().CapabilityId)!));
        var ownership = Substitute.For<IAgentTargetOwnershipService>();
        ownership.GetDenialReasonAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<JsonElement>(), Arg.Any<CancellationToken>())
            .Returns((string?)null);
        var stepUp = Substitute.For<IAgentStepUpAuthorizationBridge>();
        stepUp.GetRequiredConfirmationAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((AgentConfirmationRequirement?)null);
        var executor = new AgentOperationExecutor(catalog, policy, Substitute.For<IAgentAuditService>(), ownership, stepUp,
            registry, previewer, store, unitOfWork,
            NullLogger<AgentOperationExecutor>.Instance);

        var response = await executor.ExecuteAsync(new AgentExecuteOperationRequest(user.Id, "set_proactive_astra",
            arguments, AgentExecutionSurface.Chat, AgentAuthMethod.Jwt, ConfirmationToken: "stored-token"));

        response.Operation.Status.Should().Be(AgentOperationStatus.Succeeded, response.Operation.PolicyReason);
        user.ProactiveAiEnabled.Should().Be(enabled);
        await store.Received(1).RecordExecutionAsync(user.Id, Arg.Any<Guid>(), Arg.Any<AgentOperationResult>());
    }

    private static JsonElement Arguments(bool enabled) =>
        JsonSerializer.SerializeToElement(new { enabled });

    private static IGenericRepository<User> UserRepository(User user)
    {
        var repository = Substitute.For<IGenericRepository<User>>();
        repository.GetByIdAsync(user.Id, Arg.Any<CancellationToken>()).Returns(user);
        repository.FindOneTrackedAsync(Arg.Any<Expression<Func<User, bool>>>(),
                Arg.Any<Func<IQueryable<User>, IQueryable<User>>?>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Expression<Func<User, bool>>>(0).Compile()(user) ? user : null);
        return repository;
    }

    private static ServiceProvider Services(IGenericRepository<User> repository, IUnitOfWork unitOfWork)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMediatR(configuration =>
        {
            configuration.RegisterServicesFromAssemblyContaining<SetProactiveAiEnabledCommand>();
            configuration.AddOpenBehavior(typeof(ConcurrencyRetryBehavior<,>));
            configuration.AddOpenBehavior(typeof(ValidationBehavior<,>));
            configuration.AddOpenBehavior(typeof(IdempotencyBehavior<,>));
        });
        services.AddValidatorsFromAssemblyContaining<SetProactiveAiEnabledCommand>();
        services.AddSingleton(Substitute.For<IIdempotencyContext>());
        services.AddSingleton(Substitute.For<IIdempotencyStore>());
        services.AddSingleton(repository);
        services.AddSingleton(unitOfWork);
        services.AddSingleton<IPayGateService>(new PayGateService(
            Substitute.For<IGenericRepository<Habit>>(), repository,
            Substitute.For<IAppConfigService>(), Substitute.For<IUserDateService>(), Substitute.For<IFeatureFlagService>()));
        return services.BuildServiceProvider();
    }
}
