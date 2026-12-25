using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Orbit.Domain.Events;
using Orbit.Infrastructure.Events;

namespace Orbit.Infrastructure.Tests.Events;

public class AccountEventReplaySinceTests
{
    private readonly FakeTimeProvider _clock = new();
    private readonly Guid _userId = Guid.NewGuid();

    [Fact]
    public void ReplaysOnlyTheChangesSinceTheStartOfTheApp()
    {
        using var bus = CreateAgedBus();
        Publish(bus, "tag");
        _clock.Advance(TimeSpan.FromSeconds(5));
        Publish(bus, "habit");
        _clock.Advance(TimeSpan.FromSeconds(1));
        Publish(bus, "goal");
        _clock.Advance(TimeSpan.FromSeconds(1));

        var subscription = Subscribe(bus, null, TimeSpan.FromSeconds(2));

        using var lease = subscription.Lease;
        subscription.Replayed.Should().BeTrue();
        subscription.Resync.Should().BeFalse();
        Kinds(subscription).Should().Equal("habit", "goal");
    }

    [Fact]
    public void PromisesAnAccountWithNoChange()
    {
        using var bus = CreateAgedBus();

        var subscription = Subscribe(bus, null, TimeSpan.FromSeconds(2));

        using var lease = subscription.Lease;
        subscription.Replayed.Should().BeTrue();
        subscription.Replay.Should().BeEmpty();
    }

    [Fact]
    public void ReplaysNothingWithoutAnAge()
    {
        using var bus = CreateAgedBus();
        Publish(bus, "habit");

        var subscription = Subscribe(bus, null, null);

        using var lease = subscription.Lease;
        subscription.Replayed.Should().BeFalse();
        subscription.Replay.Should().BeEmpty();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void PromisesNothingWhenTheServerStartedAfterTheApp(int serverAgeSeconds)
    {
        using var bus = new InMemoryAccountEventBus(clock: _clock);
        Publish(bus, "habit");
        _clock.Advance(TimeSpan.FromSeconds(serverAgeSeconds));

        var subscription = Subscribe(bus, null, TimeSpan.FromSeconds(2));

        using var lease = subscription.Lease;
        subscription.Replayed.Should().BeFalse();
        subscription.Replay.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PromisesNothingWhenAFullBufferDroppedANewerChange(bool droppedIsNewer)
    {
        using var bus = CreateAgedBus();
        Publish(bus, "tag");
        _clock.Advance(TimeSpan.FromSeconds(5));
        for (var i = 0; i < (droppedIsNewer ? 257 : 256); i++) Publish(bus, "habit");
        _clock.Advance(TimeSpan.FromSeconds(1));

        var subscription = Subscribe(bus, null, TimeSpan.FromSeconds(2));

        using var lease = subscription.Lease;
        subscription.Replayed.Should().Be(!droppedIsNewer);
        subscription.Replay.Should().HaveCount(droppedIsNewer ? 0 : 256);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheLastEventIdWinsOverTheAge(bool known)
    {
        using var bus = CreateAgedBus();
        Publish(bus, "tag");
        var seen = Subscribe(bus, null, TimeSpan.FromSeconds(2));
        using var seenLease = seen.Lease;
        Publish(bus, "goal");

        var subscription = Subscribe(bus, known ? seen.Replay[0].Id : "missing.1", TimeSpan.FromSeconds(2));

        using var lease = subscription.Lease;
        subscription.Replayed.Should().BeFalse();
        subscription.Resync.Should().Be(!known);
        Kinds(subscription).Should().Equal(known ? ["goal"] : []);
    }

    private InMemoryAccountEventBus CreateAgedBus()
    {
        var bus = new InMemoryAccountEventBus(clock: _clock);
        _clock.Advance(TimeSpan.FromHours(1));
        return bus;
    }

    private void Publish(InMemoryAccountEventBus bus, string kind) =>
        bus.Publish(_userId, new AccountEventPayload(1, [new AccountChange(kind, "update", [Guid.NewGuid()])]));

    private AccountEventSubscription Subscribe(InMemoryAccountEventBus bus, string? lastEventId, TimeSpan? since)
    {
        bus.TrySubscribe(_userId, Guid.NewGuid(), lastEventId, out var subscription, since).Should().BeTrue();
        return subscription!;
    }

    private static IEnumerable<string> Kinds(AccountEventSubscription subscription) =>
        subscription.Replay.Select(item => item.Data.Changes.Single().Kind);
}
