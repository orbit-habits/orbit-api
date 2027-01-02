using System.Text.Json.Serialization;

namespace Orbit.Domain.Events;

public sealed record AccountChange(
    string Kind,
    string Op,
    IReadOnlyList<Guid> Ids,
    IReadOnlyList<DateOnly>? Dates = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? ShowGeneralOnToday = null);

public sealed record AccountEventPayload(int V, IReadOnlyList<AccountChange> Changes, string? Origin = null);

public sealed record PublishedAccountEvent(string Id, string Type, AccountEventPayload Data);

public sealed record AccountEventSubscription(
    string ConnectionId,
    IReadOnlyList<PublishedAccountEvent> Replay,
    bool Resync,
    bool Replayed,
    System.Threading.Channels.ChannelReader<PublishedAccountEvent> Reader,
    CancellationToken SessionClosed,
    IDisposable Lease);

/// <summary>
/// This process-local transport needs a backplane before a second API instance is started.
/// A Postgres LISTEN connection through the session pooler or Render Key Value can carry it.
/// </summary>
public interface IAccountEventBus
{
    /// <summary>
    /// Opens a stream. <paramref name="lastEventId"/> wins over <paramref name="since"/>, the age of the first change to replay.
    /// <see cref="AccountEventSubscription.Replayed"/> is true only when the replay from <paramref name="since"/> misses no change.
    /// </summary>
    bool TrySubscribe(Guid userId, Guid sessionId, string? lastEventId, out AccountEventSubscription? subscription, TimeSpan? since = null);
    void Publish(Guid userId, AccountEventPayload payload, bool resync = false);

    /// <summary>
    /// Sends a <c>conversation</c> event in the id sequence of the account. Installed apps drop an event name that they
    /// do not know, so a message reads no account data on them.
    /// </summary>
    void PublishConversation(Guid userId, AccountEventPayload payload);
    /// <summary>Watches a device session ID or API key ID for revocation without consuming a feed connection.</summary>
    IDisposable WatchSession(Guid sessionId, out CancellationToken closed);
    void CloseSession(Guid sessionId);
    void CloseSessions(IReadOnlyCollection<Guid> sessionIds);
    void CloseAccount(Guid userId);
}

/// <summary>
/// The collected account event state at a savepoint. Only the collector that made it can restore it.
/// </summary>
public abstract record AccountEventCheckpoint;

public interface IAccountEventCollector
{
    void MarkResync(Guid userId);

    /// <summary>Publishes a <c>conversation</c> event at the commit, for a change that the change tracker cannot see.</summary>
    void MarkConversation(Guid userId, Guid conversationId, string op);
    void Clear();

    /// <summary>
    /// Captures the pending events, the resync, revoked-session, deleted-user and auth-user sets, and the origin.
    /// </summary>
    AccountEventCheckpoint Checkpoint();

    /// <summary>
    /// Returns the collector to <paramref name="checkpoint"/> after a savepoint rollback, with no staged save.
    /// </summary>
    void Restore(AccountEventCheckpoint checkpoint);
}
