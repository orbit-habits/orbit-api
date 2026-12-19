using FluentAssertions;
using FluentValidation;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Orbit.Api.Controllers;
using Orbit.Application.Chat.Queries;
using Orbit.Application.FeatureFlags;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Services;
using Orbit.Infrastructure.Tests.Persistence;

namespace Orbit.Infrastructure.Tests.Controllers;

public sealed class AdminFailedTurnsTests : IDisposable
{
    private static readonly DateTime Start = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly SqliteOrbitDbContextFactory _factory = new(new EncryptionService(
        Options.Create(new EncryptionSettings { Key = Convert.ToBase64String(new byte[32]) }),
        NullLogger<EncryptionService>.Instance));
    private readonly ServiceProvider _services;
    private readonly AdminController _controller;

    public AdminFailedTurnsTests()
    {
        _services = RealMediator.Create(services => services.AddSingleton<IGenericRepository<FailedAiTurn>>(
            new GenericRepository<FailedAiTurn>(_factory.Context)));
        _controller = new AdminController(RealMediator.Of(_services), NullLogger<AdminController>.Instance);
    }

    public void Dispose()
    {
        _services.Dispose();
        _factory.Dispose();
    }

    [Fact]
    public async Task ListFailedTurns_ReturnsOnlyLaterRecordsOldestFirstAPageAtATime()
    {
        var user = User.Create("Failed", "failed@example.com").Value;
        _factory.Context.Add(user);
        for (var minute = GetFailedTurnsQuery.PageSize + 1; minute >= 0; minute--)
            _factory.Context.Add(FailedAiTurn.Create(user.Id, $"message {minute}", "pt-BR", ["FIRST", "SECOND"],
                "commit", "request", """[{"title":"Run"}]""", Start.AddMinutes(minute)));
        await _factory.Context.SaveChangesAsync();
        _factory.Context.ChangeTracker.Clear();

        var first = await Read(Start);
        var last = await Read(first.Items[^1].CreatedAtUtc);

        first.HasMore.Should().BeTrue();
        first.Items.Select(item => item.Message).Should()
            .Equal(Enumerable.Range(1, GetFailedTurnsQuery.PageSize).Select(minute => $"message {minute}"));
        var record = first.Items[0];
        record.Locale.Should().Be("pt-BR");
        record.ErrorCodes.Should().Equal("FIRST", "SECOND");
        record.ApiCommit.Should().Be("commit");
        record.RequestId.Should().Be("request");
        record.Habits[0].GetProperty("title").GetString().Should().Be("Run");
        last.HasMore.Should().BeFalse();
        last.Items.Should().ContainSingle().Which.Message.Should().Be($"message {GetFailedTurnsQuery.PageSize + 1}");
    }

    [Fact]
    public async Task ListFailedTurns_OrdersTurnsOfTheSameTimeById()
    {
        var user = User.Create("Failed", "failed@example.com").Value;
        var turns = Enumerable.Range(0, 3)
            .Select(index => FailedAiTurn.Create(user.Id, $"message {index}", null, ["CODE"], null, null, "[]", Start))
            .ToList();
        _factory.Context.Add(user);
        _factory.Context.AddRange(turns);
        await _factory.Context.SaveChangesAsync();
        _factory.Context.ChangeTracker.Clear();

        var page = await Read(Start.AddMinutes(-1));

        page.Items.Select(item => item.Id).Should()
            .Equal(turns.Select(turn => turn.Id).OrderBy(id => id.ToString(), StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(AgentCapabilityIds.FailedTurnsRead)]
    [InlineData(FeatureFlagActions.CapabilityId)]
    public void AdminCapability_HasANameAndADescription(string capabilityId)
    {
        var capability = new AgentCatalogService().GetCapability(capabilityId)!;

        capability.DisplayName.Should().NotBeNullOrWhiteSpace();
        capability.Description.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void FailedTurnsRead_IsAReadOnlyCapability()
    {
        var capability = new AgentCatalogService().GetCapability(AgentCapabilityIds.FailedTurnsRead)!;

        capability.IsMutation.Should().BeFalse();
        capability.IsPhaseOneReadOnly.Should().BeTrue();
    }

    [Fact]
    public async Task ListFailedTurns_WithoutATime_IsRejected()
    {
        var act = () => _controller.ListFailedTurns(default, CancellationToken.None);

        await act.Should().ThrowAsync<ValidationException>();
    }

    [Fact]
    public void ListFailedTurns_IsCatalogedAsAnAdminReadThatAgentsAreNotOffered()
    {
        var catalog = new AgentCatalogService();

        catalog.GetCapability(AgentCapabilityIds.FailedTurnsRead)!.ControllerActionKeys
            .Should().Equal($"{nameof(AdminController)}.{nameof(AdminController.ListFailedTurns)}");
        catalog.GetCapabilities().Should().NotContain(capability => capability.Id == AgentCapabilityIds.FailedTurnsRead);
    }

    private async Task<GetFailedTurnsResponse> Read(DateTime after)
    {
        var utc = new DateTimeOffset(DateTime.SpecifyKind(after, DateTimeKind.Utc));
        var result = await _controller.ListFailedTurns(utc, CancellationToken.None);
        return result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<GetFailedTurnsResponse>().Subject;
    }
}
