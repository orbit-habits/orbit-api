using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.ApiKeys.Commands;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;

namespace Orbit.Application.Tests.Chat.Tools;

public class ManageApiKeysToolTests : IDisposable
{
    private readonly ChatToolPipeline _pipeline = new();
    private readonly ManageApiKeysTool _tool;
    private Guid UserId => _pipeline.User.Id;

    public ManageApiKeysToolTests() => _tool = new ManageApiKeysTool(_pipeline.Mediator);

    public void Dispose() => _pipeline.Dispose();

    [Theory]
    [InlineData("not-a-timestamp")]
    [InlineData("2099-04-20")]
    public async Task ExecuteAsync_CreateWithInvalidExpiry_ReturnsValidationError(string expiry)
    {
        var result = await Execute($$"""{"action":"create","name":"Claude","expires_at_utc":"{{expiry}}"}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Be("expires_at_utc must be a valid ISO-8601 UTC timestamp.");
        _pipeline.ApiKeys.Should().BeEmpty();
        await _pipeline.UnitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("2099-04-20T18:00:00Z")]
    [InlineData("2099-04-20T15:00:00-03:00")]
    public async Task ExecuteAsync_CreateWithValidExpiry_PassesParsedUtcTimestampToCommand(string expiry)
    {
        var expectedExpiry = new DateTime(2099, 4, 20, 18, 0, 0, DateTimeKind.Utc);

        var result = await Execute($$"""{"action":"create","name":"Claude","expires_at_utc":"{{expiry}}"}""");

        result.Success.Should().BeTrue();
        var saved = _pipeline.ApiKeys.Should().ContainSingle().Subject;
        saved.UserId.Should().Be(UserId);
        saved.Name.Should().Be("Claude");
        saved.ExpiresAtUtc.Should().Be(expectedExpiry);
        result.Payload.Should().BeOfType<CreateApiKeyResponse>().Which.ExpiresAtUtc.Should().Be(expectedExpiry);
        await _pipeline.UnitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    private async Task<ToolResult> Execute(string json) =>
        await _tool.ExecuteAsync(JsonDocument.Parse(json).RootElement, UserId, CancellationToken.None);
}
