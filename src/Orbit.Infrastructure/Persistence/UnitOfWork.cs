using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Events;
using Orbit.Infrastructure.Configuration;

namespace Orbit.Infrastructure.Persistence;

public sealed class UnitOfWork(
    OrbitDbContext context,
    DatabaseConnectionSettings databaseSettings,
    IAccountEventCollector? eventCollector = null,
    HabitScheduleSnapshotStore? scheduleSnapshots = null)
    : IUnitOfWork, IAsyncDisposable
{
    private readonly List<Action> _afterCommit = [];
    private readonly HashSet<string> _advisoryLocks = new(StringComparer.Ordinal);
    private readonly HashSet<Guid> _userRowLocks = [];
    private IDbContextTransaction? _lockTransaction;
    public bool HasActiveTransaction => context.Database.CurrentTransaction is not null;

    public void AfterCommit(Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        if (HasActiveTransaction) _afterCommit.Add(callback);
        else callback();
    }

    public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        return context.SaveChangesAsync(cancellationToken);
    }

    public async Task ExecuteInTransactionAsync(
        Func<CancellationToken, Task> operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);

        await ExecuteInTransactionAsync<object?>(async ct =>
        {
            await operation(ct);
            return null;
        }, cancellationToken);
    }

    public Task<T> ExecuteInTransactionAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken = default) => ExecuteTransactionAsync(operation, cancellationToken, true);

    public Task<T> ExecuteReplayableInTransactionAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken = default) => ExecuteTransactionAsync(operation, cancellationToken, false);

    private async Task<T> ExecuteTransactionAsync<T>(Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken, bool verifyCommit)
    {
        ArgumentNullException.ThrowIfNull(operation);

        // Join an ambient transaction (e.g. IdempotencyBehavior's) rather than nest, which Npgsql forbids: https://github.com/thomasluizon/orbit-ui-mobile/issues/243
        if (!UseRelationalTransactionPath() || context.Database.CurrentTransaction is not null)
        {
            return await operation(cancellationToken);
        }

        using var deadline = new TransactionDeadline(context, databaseSettings, cancellationToken);

        try
        {
            var result = await VerifiedTransaction.ExecuteAsync(context, operation, () =>
            {
                context.ChangeTracker.Clear();
                scheduleSnapshots?.Invalidate();
                eventCollector?.Clear();
                _afterCommit.Clear();
                ClearHeldLocks();
            }, deadline.OperationToken, deadline.CompletionToken, verifyCommit);
            ClearHeldLocks();
            DispatchAfterCommit();
            return result;
        }
        catch (OperationCanceledException) when (deadline.IsExpired)
        {
            _afterCommit.Clear();
            ClearHeldLocks();
            throw new TimeoutException(
                $"Transaction exceeded the {databaseSettings.TransactionTimeoutSeconds}s timeout and was rolled back.");
        }
        catch
        {
            _afterCommit.Clear();
            ClearHeldLocks();
            throw;
        }
    }

    public async Task ExecuteOnceInTransactionAsync(
        Func<CancellationToken, Task> operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        if (!UseRelationalTransactionPath() || context.Database.CurrentTransaction is not null)
        {
            await operation(cancellationToken);
            return;
        }

        using var deadline = new TransactionDeadline(context, databaseSettings, cancellationToken);
        var token = deadline.OperationToken;
        try
        {
            var strategy = context.Database.CreateExecutionStrategy();
            await using var transaction = await strategy.ExecuteAsync(() => context.Database.BeginTransactionAsync(token));
            await new SingleAttemptExecutionStrategy(context).ExecuteAsync(async () =>
            {
                try
                {
                    await operation(token);
                    await transaction.CommitAsync(deadline.CompletionToken);
                }
                catch
                {
                    context.ChangeTracker.Clear();
                    scheduleSnapshots?.Invalidate();
                    eventCollector?.Clear();
                    _afterCommit.Clear();
                    ClearHeldLocks();
                    throw;
                }
            });
            ClearHeldLocks();
            DispatchAfterCommit();
        }
        catch (OperationCanceledException) when (deadline.IsExpired)
        {
            throw new TimeoutException(
                $"Transaction exceeded the {databaseSettings.TransactionTimeoutSeconds}s timeout and was rolled back.");
        }
    }

    public async Task<T> ExecuteInSavepointAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken = default)
    {
        var transaction = context.Database.CurrentTransaction;
        if (transaction is null)
            return await ExecuteInTransactionAsync(operation, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        using var completionCts = CancellationTokenSource.CreateLinkedTokenSource(context.TransactionCompletionToken ?? CancellationToken.None);
        completionCts.CancelAfter(TimeSpan.FromSeconds(databaseSettings.CommandTimeoutSeconds));
        var name = $"orbit_{Guid.NewGuid():N}";
        var callbackCount = _afterCommit.Count;
        var checkpoint = eventCollector?.Checkpoint();
        SyncLockTransaction();
        var advisorySnapshot = _advisoryLocks.ToArray();
        var userRowSnapshot = _userRowLocks.ToArray();
        await transaction.CreateSavepointAsync(name, completionCts.Token);
        try
        {
            var result = await operation(cancellationToken);
            await transaction.ReleaseSavepointAsync(name, completionCts.Token);
            return result;
        }
        catch
        {
            try { await transaction.RollbackToSavepointAsync(name, CancellationToken.None); }
            finally
            {
                context.ChangeTracker.Clear();
                scheduleSnapshots?.Invalidate();
                if (checkpoint is not null) eventCollector!.Restore(checkpoint);
                _afterCommit.RemoveRange(callbackCount, _afterCommit.Count - callbackCount);
                _advisoryLocks.Clear();
                _advisoryLocks.UnionWith(advisorySnapshot);
                _userRowLocks.Clear();
                _userRowLocks.UnionWith(userRowSnapshot);
            }
            throw;
        }
    }

    public async Task AcquireAdvisoryLockAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);

        if (context.Database.ProviderName?.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) != true)
            return;

        if (SyncLockTransaction() && !_advisoryLocks.Add(key))
            return;

        try
        {
            await context.Database.ExecuteSqlRawAsync(
                "SELECT pg_advisory_xact_lock(hashtext({0}))",
                [key],
                cancellationToken);
        }
        catch
        {
            _advisoryLocks.Remove(key);
            throw;
        }
    }

    public async Task AcquireUserRowLockAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        if (SyncLockTransaction() && !_userRowLocks.Add(userId))
            return;

        try
        {
            await UserRowLock.AcquireAsync(context, userId, cancellationToken);
        }
        catch
        {
            _userRowLocks.Remove(userId);
            throw;
        }
    }

    private bool SyncLockTransaction()
    {
        var current = context.Database.CurrentTransaction;
        if (!ReferenceEquals(current, _lockTransaction))
        {
            _advisoryLocks.Clear();
            _userRowLocks.Clear();
            _lockTransaction = current;
        }
        return current is not null;
    }

    private void ClearHeldLocks()
    {
        _advisoryLocks.Clear();
        _userRowLocks.Clear();
        _lockTransaction = null;
    }

    public void DiscardChanges()
    {
        foreach (var entry in context.ChangeTracker.Entries().ToList())
        {
            entry.State = entry.State switch
            {
                EntityState.Added => EntityState.Detached,
                EntityState.Modified or EntityState.Deleted => EntityState.Unchanged,
                _ => entry.State
            };
        }
    }

    public void ResetTracking()
    {
        context.ChangeTracker.Clear();
        scheduleSnapshots?.Invalidate();
    }

    private void DispatchAfterCommit()
    {
        var callbacks = _afterCommit.ToArray();
        _afterCommit.Clear();
        foreach (var callback in callbacks) callback();
    }

    public void Dispose()
    {
        context.Dispose();
        GC.SuppressFinalize(this);
    }

    public async ValueTask DisposeAsync()
    {
        await context.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    private sealed class SingleAttemptExecutionStrategy(OrbitDbContext context)
        : ExecutionStrategy(context, 0, TimeSpan.Zero)
    {
        protected override bool ShouldRetryOn(Exception exception) => false;
    }

    private bool UseRelationalTransactionPath()
    {
        return context.Database.IsRelational()
            && context.Database.ProviderName?.Contains("InMemory", StringComparison.OrdinalIgnoreCase) != true;
    }
}
