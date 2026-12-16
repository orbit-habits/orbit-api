using System.Text.Json;
using FluentAssertions;

namespace Orbit.Infrastructure.Tests.Controllers;

public class SyncBatchDeprecationTests
{
    [Theory]
    [InlineData("openapi.json")]
    [InlineData("openapi_v2.json")]
    [InlineData("openapi_v1-r2.json")]
    [InlineData("openapi_v2-r2.json")]
    public void GeneratedOpenApi_SyncBatchRouteRemainsAvailableAndDeprecated(string file)
    {
        var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/Orbit.Api", file));
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));

        document.RootElement.GetProperty("paths").GetProperty("/api/Sync/batch").GetProperty("post")
            .GetProperty("deprecated").GetBoolean().Should().BeTrue();
    }
}
