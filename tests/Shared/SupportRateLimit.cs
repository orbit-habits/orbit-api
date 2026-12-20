using Microsoft.EntityFrameworkCore;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Services;

namespace Orbit.Tests.Shared;

internal static class SupportRateLimit
{
    /// <summary>The real limiter over its own in-memory database, so each caller starts with an empty window.</summary>
    public static IDistributedRateLimitService Create() =>
        new DistributedRateLimitService(
            new OrbitDbContext(new DbContextOptionsBuilder<OrbitDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options),
            TimeProvider.System);
}
