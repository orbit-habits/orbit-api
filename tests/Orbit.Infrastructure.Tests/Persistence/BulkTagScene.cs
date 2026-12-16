using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Orbit.Domain.Entities;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Tests.Persistence;

internal sealed class BulkTagScene : IDisposable
{
    public CountingDbCommandInterceptor Counter { get; } = new();
    public SqliteOrbitDbContextFactory Factory { get; }
    public OrbitDbContext Db => Factory.Context;
    public User Owner { get; } = User.Create("Owner", "owner@example.com").Value;
    public User Other { get; } = User.Create("Other", "other@example.com").Value;
    public int Saves { get; private set; }
    public MemoryCache Cache { get; } = new(new MemoryCacheOptions());

    public BulkTagScene()
    {
        Factory = new SqliteOrbitDbContextFactory(Counter);
        Db.Users.AddRange(Owner, Other);
        Db.SaveChanges();
        Db.SavingChanges += (_, _) => Saves++;
    }

    public async Task<List<Tag>> SeedTags(User user, int count, string prefix = "Tag")
    {
        var tags = Enumerable.Range(0, count)
            .Select(i => Tag.Create(user.Id, $"{prefix}{i}", "#112233").Value).ToList();
        Db.Tags.AddRange(tags);
        await Db.SaveChangesAsync();
        return tags;
    }

    public void Begin()
    {
        Db.ChangeTracker.Clear();
        Counter.Reset();
        Saves = 0;
    }

    public GenericRepository<T> Repository<T>() where T : Orbit.Domain.Common.Entity => new(Db);
    public UnitOfWork Unit() => new(Db, new DatabaseConnectionSettings());

    public void Dispose()
    {
        Cache.Dispose();
        Factory.Dispose();
    }
}
