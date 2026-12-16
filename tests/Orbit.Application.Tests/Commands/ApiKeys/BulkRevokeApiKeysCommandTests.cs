using System.Linq.Expressions;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;
using Orbit.Application.ApiKeys.Commands;
using Orbit.Application.ApiKeys.Services;
using Orbit.Application.ApiKeys.Validators;
using Orbit.Application.Auth.Services;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Application.Tests.Chat.Tools;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Tests.Commands.ApiKeys;

public sealed class BulkRevokeApiKeysCommandTests : IDisposable
{
    private readonly ChatToolPipeline app = new();
    private Guid UserId => app.User.Id;

    public void Dispose() => app.Dispose();

    private List<ApiKey> SeedKeys(Guid owner, int count)
    {
        var keys = Enumerable.Range(0, count).Select(i => ApiKey.Create(owner, $"Key {i}").Value.Entity).ToList();
        app.ApiKeys.AddRange(keys);
        return keys;
    }

    [Theory]
    [InlineData(3)]
    [InlineData(80)]
    public async Task Revokes_Every_Key_With_One_Save(int count)
    {
        var keys = SeedKeys(UserId, count);

        var result = await app.Mediator.Send(new BulkRevokeApiKeysCommand(UserId, keys.Select(k => k.Id).ToList()));

        result.Value.Results.Should().HaveCount(count).And.OnlyContain(item => item.Status == BulkRevokeStatuses.Success);
        keys.Should().OnlyContain(k => k.IsRevoked);
        await app.UnitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Another_Account_Unknown_And_Duplicate_Ids_Do_Not_Stop_The_Valid_Ones()
    {
        var own = SeedKeys(UserId, 2);
        var foreign = SeedKeys(Guid.NewGuid(), 1)[0];
        var unknown = Guid.NewGuid();
        var ids = new[] { own[0].Id, foreign.Id, unknown, own[1].Id, own[0].Id };

        var result = await app.Mediator.Send(new BulkRevokeApiKeysCommand(UserId, ids));

        result.Value.Results.Select(item => item.Status).Should().Equal(
            BulkRevokeStatuses.Success, BulkRevokeStatuses.NotFound, BulkRevokeStatuses.NotFound, BulkRevokeStatuses.Success, BulkRevokeStatuses.Invalid);
        foreign.IsRevoked.Should().BeFalse();
        own.Should().OnlyContain(k => k.IsRevoked);
        await app.UnitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    private (BulkRevokeApiKeysCommandHandler Handler, EmailChallengeService Challenges, IUnitOfWork Unit) StepUpHandler(List<ApiKey> keys)
    {
        var repository = Substitute.For<IGenericRepository<ApiKey>>();
        repository.FindTrackedAsync(Arg.Any<Expression<Func<ApiKey, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(call => keys.Where(call.Arg<Expression<Func<ApiKey, bool>>>().Compile()).ToList());
        var config = Substitute.For<IAppConfigService>();
        config.GetAsync(AppConfigKeys.RequireApiKeyCreationStepUp, false, Arg.Any<CancellationToken>()).Returns(true);
        var users = Substitute.For<IGenericRepository<User>>();
        users.GetByIdAsync(UserId, Arg.Any<CancellationToken>()).Returns(app.User);
        var payGate = new PayGateService(Substitute.For<IGenericRepository<Habit>>(), users, config,
            Substitute.For<IUserDateService>(), Substitute.For<IFeatureFlagService>());
        var cache = new MemoryCache(new MemoryCacheOptions());
        var challenges = new EmailChallengeService(ChallengeTestDatabase.For(cache).Store(TimeProvider.System));
        var unit = Substitute.For<IUnitOfWork>();
        var handler = new BulkRevokeApiKeysCommandHandler(repository, payGate, unit, cache, new ApiKeyManagementAuthorization(config, challenges));
        return (handler, challenges, unit);
    }

    [Fact]
    public async Task The_Emailed_Code_Is_Checked_Once_For_The_Whole_List()
    {
        var keys = Enumerable.Range(0, 3).Select(i => ApiKey.Create(UserId, $"Key {i}").Value.Entity).ToList();
        var (handler, challenges, unit) = StepUpHandler(keys);
        var command = new BulkRevokeApiKeysCommand(UserId, keys.Select(k => k.Id).ToList());

        var refused = await handler.Handle(command, default);

        refused.ErrorCode.Should().Be(ErrorCodes.ApiKeyCreationChallengeRequired);
        keys.Should().OnlyContain(k => !k.IsRevoked);
        await unit.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());

        await challenges.AuthorizeOnceAsync(EmailChallengeOperation.ApiKeyManagement, UserId, TimeSpan.FromMinutes(10));
        var accepted = await handler.Handle(command, default);

        accepted.IsSuccess.Should().BeTrue();
        keys.Should().OnlyContain(k => k.IsRevoked);
        await unit.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(0, ValidationErrorCodes.BulkApiKeyIdsRequired)]
    [InlineData(100, null)]
    [InlineData(101, ValidationErrorCodes.BulkApiKeyLimit)]
    public async Task The_Validator_Refuses_An_Empty_List_And_More_Than_100_Ids(int count, string? code)
    {
        var ids = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToList();

        var validation = await new BulkRevokeApiKeysCommandValidator().ValidateAsync(new BulkRevokeApiKeysCommand(UserId, ids));

        validation.Errors.Select(e => e.ErrorCode).FirstOrDefault().Should().Be(code);
    }

    [Fact]
    public async Task Tool_Refuses_101_Ids_Whole_Before_Any_Write()
    {
        var keys = SeedKeys(UserId, 1);
        var ids = keys.Select(k => k.Id).Concat(Enumerable.Range(0, 100).Select(_ => Guid.NewGuid())).ToList();
        var args = JsonSerializer.SerializeToElement(new { action = "revoke", key_ids = ids });

        var result = await new ManageApiKeysTool(app.Mediator).ExecuteAsync(args, UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("100");
        keys[0].IsRevoked.Should().BeFalse();
        await app.UnitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Tool_Revokes_Many_Keys_In_One_Save_And_Lists_Each_Result()
    {
        var keys = SeedKeys(UserId, 5);
        var args = JsonSerializer.SerializeToElement(new { action = "revoke", key_id = (string?)null, key_ids = keys.Select(k => k.Id) });

        var result = await new ManageApiKeysTool(app.Mediator).ExecuteAsync(args, UserId, CancellationToken.None);

        result.Success.Should().BeTrue();
        result.Payload.Should().BeOfType<BulkRevokeApiKeysResult>().Which.Results.Should().HaveCount(5);
        JsonSerializer.SerializeToElement(new ManageApiKeysTool(app.Mediator).GetParameterSchema())
            .GetProperty("properties").GetProperty("key_ids").GetProperty("maxItems").GetInt32().Should().Be(100);
        await app.UnitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }
}
