using FluentAssertions;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Tests.Persistence;

public class StoredPrecisionTests
{
    [Theory]
    [InlineData(1234567, 1234560)]
    [InlineData(1234560, 1234560)]
    [InlineData(9, 0)]
    public void StoredPrecision_CutsToTheMicrosecondsThatPostgresKeeps(long ticks, long expected)
    {
        var second = new DateTime(2026, 7, 31, 12, 0, 0, DateTimeKind.Utc);

        var stored = OrbitDbContext.StoredPrecision(second.AddTicks(ticks));

        stored.Should().Be(second.AddTicks(expected));
        stored.Kind.Should().Be(DateTimeKind.Utc);
    }
}
