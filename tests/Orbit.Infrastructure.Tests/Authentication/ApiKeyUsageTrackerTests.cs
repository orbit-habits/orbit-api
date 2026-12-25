using System.Data.Common;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Orbit.Domain.Entities;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Tests.Persistence;

namespace Orbit.Infrastructure.Tests.Authentication;

public class ApiKeyUsageTrackerTests
{
    [Fact]
    public async Task RapidCalls_SendOneUpdateUntilOneMinutePasses()
    {
        var commands = new CountingDbCommandInterceptor();
        using var factory = new SqliteOrbitDbContextFactory(commands);
        var keyId = await AddKeyAsync(factory);
        var time = new MutableTime();
        using var cache = new MemoryCache(new MemoryCacheOptions { Clock = time });
        commands.Reset();
        for (var i = 0; i < 10; i++)
        {
            await MarkUsedAsync(factory, cache, time, keyId);
            time.Advance(TimeSpan.FromSeconds(1));
        }
        commands.WriteCommandCount.Should().Be(1);
        (await LastUsedAtUtcAsync(factory)).Should().Be(time.Start.UtcDateTime);
        time.Advance(TimeSpan.FromMinutes(1));
        await MarkUsedAsync(factory, cache, time, keyId);
        (await LastUsedAtUtcAsync(factory)).Should().Be(time.GetUtcNow().UtcDateTime);
    }

    [Fact]
    public async Task FailedUpdate_IsNotRemembered()
    {
        var failure = new FailFirstWrite();
        using var factory = new SqliteOrbitDbContextFactory(failure);
        var keyId = await AddKeyAsync(factory);
        var time = new MutableTime();
        using var cache = new MemoryCache(new MemoryCacheOptions { Clock = time });
        failure.Enabled = true;

        await MarkUsedAsync(factory, cache, time, keyId);
        (await LastUsedAtUtcAsync(factory)).Should().BeNull();
        await MarkUsedAsync(factory, cache, time, keyId);

        (await LastUsedAtUtcAsync(factory)).Should().Be(time.Start.UtcDateTime);
    }

    [Fact]
    public async Task UpdateThatChangesNoRow_IsNotRemembered()
    {
        using var factory = new SqliteOrbitDbContextFactory();
        var keyId = await AddKeyAsync(factory);
        var time = new MutableTime();
        using var cache = new MemoryCache(new MemoryCacheOptions { Clock = time });
        var usedElsewhereAtUtc = time.Start.UtcDateTime.AddSeconds(-30);
        await factory.Context.ApiKeys.ExecuteUpdateAsync(setters => setters.SetProperty(key => key.LastUsedAtUtc, usedElsewhereAtUtc));

        await MarkUsedAsync(factory, cache, time, keyId);
        (await LastUsedAtUtcAsync(factory)).Should().Be(usedElsewhereAtUtc);
        time.Advance(TimeSpan.FromSeconds(31));
        await MarkUsedAsync(factory, cache, time, keyId);

        (await LastUsedAtUtcAsync(factory)).Should().Be(time.GetUtcNow().UtcDateTime);
    }

    private static async Task<Guid> AddKeyAsync(SqliteOrbitDbContextFactory factory)
    {
        var user = User.Create("Usage", "usage@example.com").Value;
        var (key, _) = ApiKey.Create(user.Id, "Usage").Value;
        factory.Context.Users.Add(user);
        factory.Context.ApiKeys.Add(key);
        await factory.Context.SaveChangesAsync();
        return key.Id;
    }

    private static async Task MarkUsedAsync(SqliteOrbitDbContextFactory factory, IMemoryCache cache, TimeProvider time, Guid keyId)
    {
        using var db = factory.CreateContext();
        await new ApiKeyUsageTracker(db, cache, time, NullLogger<ApiKeyUsageTracker>.Instance).MarkUsedAsync(keyId);
    }

    private static async Task<DateTime?> LastUsedAtUtcAsync(SqliteOrbitDbContextFactory factory)
    {
        using var db = factory.CreateContext();
        return (await db.ApiKeys.AsNoTracking().SingleAsync()).LastUsedAtUtc;
    }

    private sealed class MutableTime : TimeProvider, ISystemClock
    {
        public DateTimeOffset Start { get; } = DateTimeOffset.UtcNow;
        private TimeSpan _elapsed;
        DateTimeOffset ISystemClock.UtcNow => GetUtcNow();
        public override DateTimeOffset GetUtcNow() => Start + _elapsed;
        public void Advance(TimeSpan duration) => _elapsed += duration;
    }

    private sealed class FailFirstWrite : DbCommandInterceptor
    {
        internal bool Enabled { get; set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!Enabled) return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
            Enabled = false;
            throw new InvalidOperationException("Temporary failure");
        }
    }
}
