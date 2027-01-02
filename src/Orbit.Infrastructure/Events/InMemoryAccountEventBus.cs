using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Orbit.Domain.Events;

namespace Orbit.Infrastructure.Events;

public sealed class InMemoryAccountEventBus : IAccountEventBus, IDisposable
{
    private const int MaxStreamsPerAccount = 3;
    private const int BufferSize = 256;
    private readonly ConcurrentDictionary<Guid, AccountState> _accounts = new();
    private readonly ConcurrentDictionary<Guid, SessionState> _sessions = new();
    private readonly Timer _sweep;
    private readonly ILogger<InMemoryAccountEventBus> _logger;
    private readonly TimeProvider _clock;
    private readonly long _startedAt;

    public InMemoryAccountEventBus(ILogger<InMemoryAccountEventBus>? logger = null, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _startedAt = _clock.GetTimestamp();
        _logger = logger ?? NullLogger<InMemoryAccountEventBus>.Instance;
        _sweep = new Timer(_ => Prune(), null, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5));
    }

    public bool TrySubscribe(Guid userId, Guid sessionId, string? lastEventId, out AccountEventSubscription? subscription, TimeSpan? since = null)
    {
        while (true)
        {
            var state = _accounts.GetOrAdd(userId, _ => new AccountState());
            lock (state.Gate)
            {
                if (state.Retired) continue;
                state.LastTouchedAtUtc = DateTimeOffset.UtcNow;
                if (state.Subscribers.Count >= MaxStreamsPerAccount)
                {
                    subscription = null;
                    return false;
                }
                var replay = Array.Empty<PublishedAccountEvent>();
                var resync = false;
                var replayed = false;
                if (!string.IsNullOrEmpty(lastEventId))
                {
                    var position = state.Buffer.FindIndex(item => item.Event.Id == lastEventId);
                    if (position >= 0) replay = state.Buffer.Skip(position + 1).Select(item => item.Event).ToArray();
                    else resync = true;
                }
                else if (since is { } age && HoldsEveryChange(state, age))
                {
                    replayed = true;
                    replay = state.Buffer.Where(item => _clock.GetElapsedTime(item.PublishedAt) <= age)
                        .Select(item => item.Event).ToArray();
                }
                var channel = Channel.CreateBounded<PublishedAccountEvent>(new BoundedChannelOptions(BufferSize)
                {
                    SingleReader = false,
                    SingleWriter = false,
                    FullMode = BoundedChannelFullMode.Wait
                });
                var subscriber = new Subscriber(WatchSession(sessionId), channel);
                state.Subscribers.Add(subscriber);
                subscription = new AccountEventSubscription(Guid.NewGuid().ToString("N"), replay, resync, replayed,
                    channel.Reader, subscriber.Watch.Closed.Token, new Lease(this, userId, subscriber));
                return true;
            }
        }
    }

    public void Publish(Guid userId, AccountEventPayload payload, bool resync = false) =>
        Append(userId, resync ? "resync" : "changes", payload);

    public void PublishConversation(Guid userId, AccountEventPayload payload) => Append(userId, "conversation", payload);

    private void Append(Guid userId, string type, AccountEventPayload payload)
    {
        while (true)
        {
            var state = _accounts.GetOrAdd(userId, _ => new AccountState());
            lock (state.Gate)
            {
                if (state.Retired) continue;
                state.LastTouchedAtUtc = DateTimeOffset.UtcNow;
                var item = new PublishedAccountEvent($"{state.Epoch}.{++state.Sequence}", type, payload);
                state.Buffer.Add(new BufferedEvent(_clock.GetTimestamp(), item));
                if (state.Buffer.Count > BufferSize)
                {
                    state.NewestEvictedAt = state.Buffer[0].PublishedAt;
                    state.Buffer.RemoveAt(0);
                }
                foreach (var subscriber in state.Subscribers)
                {
                    if (subscriber.Channel.Writer.TryWrite(item)) continue;
                    if (subscriber.Channel.Reader.TryRead(out _))
                    {
                        state.DroppedEvents++;
                        _logger.LogDebug("Account event dropped for {UserId}; total {DroppedCount}", userId, state.DroppedEvents);
                    }
                    subscriber.Channel.Writer.TryWrite(item);
                }
                return;
            }
        }
    }

    public IDisposable WatchSession(Guid sessionId, out CancellationToken closed)
    {
        var watch = WatchSession(sessionId);
        closed = watch.Closed.Token;
        return watch;
    }

    private SessionWatch WatchSession(Guid sessionId)
    {
        var watch = new SessionWatch(this, sessionId);
        while (true)
        {
            var indexed = _sessions.GetOrAdd(sessionId, _ => new());
            lock (indexed.Gate)
            {
                if (indexed.Retired) continue;
                indexed.Watches.Add(watch);
                return watch;
            }
        }
    }

    private void Unwatch(Guid sessionId, SessionWatch watch)
    {
        if (!_sessions.TryGetValue(sessionId, out var indexed)) return;
        lock (indexed.Gate)
        {
            indexed.Watches.Remove(watch);
            if (indexed.Watches.Count != 0) return;
            indexed.Retired = true;
            ((ICollection<KeyValuePair<Guid, SessionState>>)_sessions).Remove(new(sessionId, indexed));
        }
    }

    public void CloseSession(Guid sessionId) => CloseSessions([sessionId]);

    public void CloseSessions(IReadOnlyCollection<Guid> sessionIds)
    {
        var watches = new List<SessionWatch>();
        foreach (var id in sessionIds.Distinct())
            if (_sessions.TryGetValue(id, out var indexed))
                lock (indexed.Gate) watches.AddRange(indexed.Watches);
        foreach (var watch in watches) watch.Close();
    }

    public void CloseAccount(Guid userId)
    {
        if (!_accounts.TryGetValue(userId, out var state)) return;
        Subscriber[] subscribers;
        lock (state.Gate) subscribers = state.Subscribers.ToArray();
        foreach (var subscriber in subscribers) subscriber.Watch.Close();
    }

    internal long DroppedEvents(Guid userId)
    {
        if (!_accounts.TryGetValue(userId, out var state)) return 0;
        lock (state.Gate) return state.DroppedEvents;
    }

    private bool HoldsEveryChange(AccountState state, TimeSpan age) =>
        _clock.GetElapsedTime(_startedAt) > age
        && (state.NewestEvictedAt is not { } evictedAt || _clock.GetElapsedTime(evictedAt) > age);

    private void Unsubscribe(Guid userId, Subscriber subscriber)
    {
        if (_accounts.TryGetValue(userId, out var state))
        {
            lock (state.Gate)
            {
                state.Subscribers.Remove(subscriber);
                state.LastTouchedAtUtc = DateTimeOffset.UtcNow;
            }
        }
        subscriber.Channel.Writer.TryComplete();
        subscriber.Watch.Dispose();
    }

    private void Prune()
    {
        var nowAtUtc = DateTimeOffset.UtcNow;
        foreach (var pair in _accounts)
            lock (pair.Value.Gate)
                if (pair.Value.Subscribers.Count == 0 && nowAtUtc - pair.Value.LastTouchedAtUtc > TimeSpan.FromMinutes(30))
                {
                    pair.Value.Retired = true;
                    ((ICollection<KeyValuePair<Guid, AccountState>>)_accounts).Remove(pair);
                }
    }

    public void Dispose()
    {
        _sweep.Dispose();
        CloseSessions(_sessions.Keys.ToArray());
    }

    private sealed class SessionState
    {
        public object Gate { get; } = new();
        public bool Retired;
        public HashSet<SessionWatch> Watches { get; } = [];
    }

    private sealed class AccountState
    {
        public object Gate { get; } = new();
        public bool Retired;
        public string Epoch { get; } = Guid.NewGuid().ToString("N");
        public long Sequence;
        public long DroppedEvents;
        public DateTimeOffset LastTouchedAtUtc = DateTimeOffset.UtcNow;
        public long? NewestEvictedAt;
        public List<BufferedEvent> Buffer { get; } = [];
        public List<Subscriber> Subscribers { get; } = [];
    }

    private readonly record struct BufferedEvent(long PublishedAt, PublishedAccountEvent Event);

    private sealed record Subscriber(SessionWatch Watch, Channel<PublishedAccountEvent> Channel);

    private sealed class SessionWatch(InMemoryAccountEventBus bus, Guid sessionId) : IDisposable
    {
        private readonly object _gate = new();
        private bool _disposed;
        public CancellationTokenSource Closed { get; } = new();
        public void Close() { lock (_gate) if (!_disposed) Closed.Cancel(); }
        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                Closed.Dispose();
            }
            bus.Unwatch(sessionId, this);
        }
    }

    private sealed class Lease(InMemoryAccountEventBus bus, Guid userId, Subscriber subscriber) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) bus.Unsubscribe(userId, subscriber);
        }
    }
}
