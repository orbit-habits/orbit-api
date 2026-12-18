using Microsoft.Extensions.Logging;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Services;

public enum PendingExecutePhase
{
    Check, Apply, Detail
}

/// <summary>
/// Times one execute of a pending operation and writes one log line when it ends, also when the execute throws or the
/// caller cancels. The database time is the sum of the command times. The rest of a phase is application work or a
/// wait outside a command, for example for a connection or a transaction commit.
/// </summary>
public sealed partial class PendingOperationExecuteTiming : IDisposable
{
    private static readonly TimeSpan SlowExecute = TimeSpan.FromSeconds(3);
    private readonly ILogger? _logger;
    private readonly Guid _pendingOperationId;
    private readonly string _correlationId;
    private readonly CancellationToken _caller;
    private readonly TimeProvider _clock;
    private readonly DatabaseCommandTotals _commands;
    private readonly TimeSpan _pausedBefore;
    private readonly double[] _phases = new double[3];
    private readonly long _started;
    private long _entered;
    private PendingExecutePhase _phase = PendingExecutePhase.Check;

    public PendingOperationExecuteTiming(ILogger? logger, Guid pendingOperationId, string correlationId,
        CancellationToken caller, TimeProvider? clock = null)
    {
        _logger = logger;
        _pendingOperationId = pendingOperationId;
        _correlationId = correlationId;
        _caller = caller;
        _clock = clock ?? TimeProvider.System;
        _commands = SlowQueryCommandInterceptor.MeasureCommands();
        _pausedBefore = GC.GetTotalPauseDuration();
        _started = _entered = _clock.GetTimestamp();
    }

    public string OperationId { get; set; } = "unknown";

    public void Enter(PendingExecutePhase phase)
    {
        var now = _clock.GetTimestamp();
        _phases[(int)_phase] += _clock.GetElapsedTime(_entered, now).TotalMilliseconds;
        _entered = now;
        _phase = phase;
    }

    public void Dispose()
    {
        Enter(_phase);
        if (_logger is null) return;
        var total = _clock.GetElapsedTime(_started, _entered);
        LogExecute(_logger, total >= SlowExecute ? LogLevel.Warning : LogLevel.Information, _pendingOperationId, OperationId,
            (long)total.TotalMilliseconds,
            (long)_phases[(int)PendingExecutePhase.Check], (long)_phases[(int)PendingExecutePhase.Apply],
            (long)_phases[(int)PendingExecutePhase.Detail], _commands.Count, (long)_commands.Milliseconds,
            (long)(GC.GetTotalPauseDuration() - _pausedBefore).TotalMilliseconds, _phase,
            _caller.IsCancellationRequested, _correlationId);
    }

    [LoggerMessage(EventId = 1, Message = "Pending operation {PendingOperationId} for {OperationId} execute took {TotalMilliseconds}ms: check {CheckMilliseconds}ms, apply {ApplyMilliseconds}ms, detail {DetailMilliseconds}ms; {CommandCount} database commands took {CommandMilliseconds}ms; GC pause {GcPauseMilliseconds}ms; last phase {LastPhase}; caller canceled {CallerCanceled} (correlation {CorrelationId})")]
    private static partial void LogExecute(ILogger logger, LogLevel level, Guid pendingOperationId, string operationId,
        long totalMilliseconds, long checkMilliseconds, long applyMilliseconds, long detailMilliseconds,
        int commandCount, long commandMilliseconds, long gcPauseMilliseconds, PendingExecutePhase lastPhase,
        bool callerCanceled, string correlationId);
}
