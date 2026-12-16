using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;
using Orbit.Application.ApiKeys.Commands;
using Orbit.Application.ApiKeys.Services;
using Orbit.Application.Auth.Services;
using Orbit.Application.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Tests.Persistence;

public class BulkApiKeyRevokeRoundTripTests
{
    [Fact]
    public async Task Revoke_ReadCountIsConstantAndOneSavePersistsEveryKey()
    {
        var small = await Run(10);
        var large = await Run(80);
        large.Selects.Should().Be(small.Selects);
        large.Saves.Should().Be(1);
        (large.Writes - small.Writes).Should().Be(70);
    }

    private static async Task<(int Selects, int Writes, int Saves)> Run(int count)
    {
        var counter = new CountingDbCommandInterceptor();
        using var factory = new SqliteOrbitDbContextFactory(counter);
        var db = factory.Context;
        var user = User.Create("Key user", "keys@example.com").Value;
        db.Users.Add(user);
        var keys = Enumerable.Range(0, count).Select(i => ApiKey.Create(user.Id, $"Key {i}").Value.Entity).ToArray();
        db.ApiKeys.AddRange(keys);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var config = Substitute.For<IAppConfigService>();
        var payGate = new PayGateService(new GenericRepository<Habit>(db), new GenericRepository<User>(db), config,
            Substitute.For<IUserDateService>(), Substitute.For<IFeatureFlagService>());
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var handler = new BulkRevokeApiKeysCommandHandler(new GenericRepository<ApiKey>(db), payGate,
            new UnitOfWork(db, new DatabaseConnectionSettings()), cache,
            new ApiKeyManagementAuthorization(config, new EmailChallengeService(ChallengeTestDatabase.For(cache).Store(TimeProvider.System))));
        var saves = 0;
        db.SavedChanges += (_, _) => saves++;
        counter.Reset();
        var result = await handler.Handle(new(user.Id, keys.Select(k => k.Id).ToList()), default);

        result.Value.Results.Should().OnlyContain(item => item.Status == BulkRevokeStatuses.Success);
        db.ApiKeys.Count(k => k.IsRevoked).Should().Be(count);
        return (counter.SelectCommandCount, counter.WriteCommandCount, saves);
    }
}
