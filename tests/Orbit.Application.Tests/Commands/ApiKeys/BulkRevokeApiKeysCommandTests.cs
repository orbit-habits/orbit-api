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

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public async Task Revokes_Three_Keys_With_One_Save()
    {
        var keys = SeedKeys(UserId, 3);

        var result = await app.Mediator.Send(new BulkRevokeApiKeysCommand(UserId, keys.Select(k => k.Id).ToList()));

        result.IsSuccess.Should().BeTrue();
        result.Value.Results.Should().OnlyContain(item => item.Status == BulkRevokeStatuses.Success);
        keys.Should().OnlyContain(k => k.IsRevoked);
        await app.UnitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Eighty_Keys_Use_One_Save()
    {
        var keys = SeedKeys(UserId, 80);

        var result = await app.Mediator.Send(new BulkRevokeApiKeysCommand(UserId, keys.Select(k => k.Id).ToList()));

        result.Value.Results.Should().HaveCount(80).And.OnlyContain(item => item.Status == BulkRevokeStatuses.Success);
        await app.UnitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Key_Of_Another_Account_And_Unknown_Id_Report_Not_Found_And_The_Rest_Revoke()
    {
        var own = SeedKeys(UserId, 2);
        var foreign = SeedKeys(Guid.NewGuid(), 1)[0];
        var unknown = Guid.NewGuid();
        var ids = new[] { own[0].Id, foreign.Id, unknown, own[1].Id };

        var result = await app.Mediator.Send(new BulkRevokeApiKeysCommand(UserId, ids));

        result.Value.Results.Select(item => item.Status).Should().Equal(
            BulkRevokeStatuses.Success, BulkRevokeStatuses.NotFound, BulkRevokeStatuses.NotFound, BulkRevokeStatuses.Success);
        foreign.IsRevoked.Should().BeFalse();
        own.Should().OnlyContain(k => k.IsRevoked);
        await app.UnitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Duplicate_Id_Is_Invalid_And_Does_Not_Revoke_Twice()
    {
        var key = SeedKeys(UserId, 1)[0];

        var result = await app.Mediator.Send(new BulkRevokeApiKeysCommand(UserId, [key.Id, key.Id]));

        result.Value.Results.Select(item => item.Status).Should().Equal(BulkRevokeStatuses.Success, BulkRevokeStatuses.Invalid);
        await app.UnitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Already_Revoked_Key_Succeeds_With_No_Save()
    {
        var key = SeedKeys(UserId, 1)[0];
        key.Revoke();

        var result = await app.Mediator.Send(new BulkRevokeApiKeysCommand(UserId, [key.Id]));

        result.Value.Results.Should().ContainSingle().Which.Status.Should().Be(BulkRevokeStatuses.Success);
        await app.UnitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    private (BulkRevokeApiKeysCommandHandler Handler, EmailChallengeService Challenges, IUnitOfWork Unit) StepUpHandler(List<ApiKey> keys)
    {
        var repository = Substitute.For<IGenericRepository<ApiKey>>();
        repository.FindTrackedAsync(Arg.Any<Expression<Func<ApiKey, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(call => keys.Where(call.Arg<Expression<Func<ApiKey, bool>>>().Compile()).ToList());
        var payGate = Substitute.For<IPayGateService>();
        payGate.CanManageApiKeys(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Result.Success());
        var config = Substitute.For<IAppConfigService>();
        config.GetAsync(AppConfigKeys.RequireApiKeyCreationStepUp, false, Arg.Any<CancellationToken>()).Returns(true);
        var cache = new MemoryCache(new MemoryCacheOptions());
        var challenges = new EmailChallengeService(ChallengeTestDatabase.For(cache).Store(TimeProvider.System));
        var unit = Substitute.For<IUnitOfWork>();
        var handler = new BulkRevokeApiKeysCommandHandler(repository, payGate, unit, cache, new ApiKeyManagementAuthorization(config, challenges));
        return (handler, challenges, unit);
    }

    [Fact]
    public async Task Without_The_Emailed_Code_Nothing_Is_Revoked()
    {
        var keys = Enumerable.Range(0, 3).Select(i => ApiKey.Create(UserId, $"Key {i}").Value.Entity).ToList();
        var (handler, _, unit) = StepUpHandler(keys);

        var result = await handler.Handle(new BulkRevokeApiKeysCommand(UserId, keys.Select(k => k.Id).ToList()), default);

        result.IsFailure.Should().BeTrue();
        result.ErrorCode.Should().Be(ErrorCodes.ApiKeyCreationChallengeRequired);
        keys.Should().OnlyContain(k => !k.IsRevoked);
        await unit.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task With_The_Emailed_Code_The_Whole_List_Revokes_With_One_Save()
    {
        var keys = Enumerable.Range(0, 3).Select(i => ApiKey.Create(UserId, $"Key {i}").Value.Entity).ToList();
        var (handler, challenges, unit) = StepUpHandler(keys);
        await challenges.AuthorizeOnceAsync(EmailChallengeOperation.ApiKeyManagement, UserId, TimeSpan.FromMinutes(10));

        var result = await handler.Handle(new BulkRevokeApiKeysCommand(UserId, keys.Select(k => k.Id).ToList()), default);

        result.IsSuccess.Should().BeTrue();
        keys.Should().OnlyContain(k => k.IsRevoked);
        await unit.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Empty_List_Is_Refused_By_The_Validator()
    {
        var validation = await new BulkRevokeApiKeysCommandValidator().ValidateAsync(new BulkRevokeApiKeysCommand(UserId, []));

        validation.Errors.Should().Contain(e => e.ErrorCode == ValidationErrorCodes.BulkApiKeyIdsRequired);
    }

    [Theory]
    [InlineData(100, true)]
    [InlineData(101, false)]
    public async Task The_Maximum_Is_100_Keys_For_Each_Call(int count, bool valid)
    {
        var ids = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToList();

        var validation = await new BulkRevokeApiKeysCommandValidator().ValidateAsync(new BulkRevokeApiKeysCommand(UserId, ids));

        validation.IsValid.Should().Be(valid);
        if (!valid)
            validation.Errors.Should().Contain(e => e.ErrorCode == ValidationErrorCodes.BulkApiKeyLimit);
    }

    [Fact]
    public async Task Tool_Refuses_101_Ids_Whole_Before_Any_Write()
    {
        var keys = SeedKeys(UserId, 1);
        var ids = keys.Select(k => k.Id).Concat(Enumerable.Range(0, 100).Select(_ => Guid.NewGuid())).ToList();
        var args = Parse(JsonSerializer.Serialize(new { action = "revoke", ids }));

        var result = await new ManageApiKeysTool(app.Mediator).ExecuteAsync(args, UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("100");
        keys[0].IsRevoked.Should().BeFalse();
        await app.UnitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Tool_Refuses_Both_Key_Id_And_Ids()
    {
        var key = SeedKeys(UserId, 1)[0];
        var args = Parse(JsonSerializer.Serialize(new { action = "revoke", key_id = key.Id, ids = new[] { key.Id } }));

        var result = await new ManageApiKeysTool(app.Mediator).ExecuteAsync(args, UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        key.IsRevoked.Should().BeFalse();
    }

    [Fact]
    public async Task Tool_Revokes_Many_Keys_In_One_Save_And_Lists_Each_Result()
    {
        var keys = SeedKeys(UserId, 5);
        var args = Parse(JsonSerializer.Serialize(new { action = "revoke", key_id = (string?)null, ids = keys.Select(k => k.Id) }));

        var result = await new ManageApiKeysTool(app.Mediator).ExecuteAsync(args, UserId, CancellationToken.None);

        result.Success.Should().BeTrue();
        result.Payload.Should().BeOfType<BulkRevokeApiKeysResult>().Which.Results.Should().HaveCount(5);
        await app.UnitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Tool_Schema_Lists_Ids_With_Max_Items_100()
    {
        var schema = JsonSerializer.SerializeToElement(new ManageApiKeysTool(app.Mediator).GetParameterSchema());

        schema.GetProperty("properties").GetProperty("ids").GetProperty("maxItems").GetInt32().Should().Be(100);
    }
}
