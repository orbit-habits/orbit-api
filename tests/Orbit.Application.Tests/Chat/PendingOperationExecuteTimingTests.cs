using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Orbit.Application.Chat;
using Orbit.Application.Tests.Common;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Services;

namespace Orbit.Application.Tests.Chat;

public class PendingOperationExecuteTimingTests
{
    [Theory]
    [InlineData(2999, LogLevel.Information)]
    [InlineData(3000, LogLevel.Warning)]
    public void Timing_LogsEveryExecute_AsAWarningOnlyFromThreeSeconds(int milliseconds, LogLevel expected)
    {
        var clock = new ChatTimingClock();
        var logger = new RecordingLogger();

        using (new PendingOperationExecuteTiming(logger, Guid.NewGuid(), "trace", default, clock))
            clock.Advance(milliseconds);

        logger.Entries.Should().ContainSingle().Which.Level.Should().Be(expected);
    }

    [Fact]
    public void Timing_CallerCancelsDuringApply_LogsPhasesAndCommandTotals()
    {
        var clock = new ChatTimingClock();
        var logger = new RecordingLogger();
        var interceptor = new SlowQueryCommandInterceptor(
            NullLogger<SlowQueryCommandInterceptor>.Instance, new DatabaseConnectionSettings());
        using var caller = new CancellationTokenSource();

        using (var timing = new PendingOperationExecuteTiming(logger, Guid.NewGuid(), "trace", caller.Token, clock))
        {
            timing.OperationId = AccountChangeSet.OperationName;
            interceptor.LogIfSlow(TimeSpan.FromMilliseconds(20));
            clock.Advance(100);
            timing.Enter(PendingExecutePhase.Apply);
            interceptor.LogIfSlow(TimeSpan.FromMilliseconds(900));
            clock.Advance(15_000);
            caller.Cancel();
        }

        logger.Entries.Should().ContainSingle().Which.Message.Should()
            .Contain("apply_account_changes execute took 15100ms: check 100ms, apply 15000ms, detail 0ms")
            .And.Contain("2 database commands took 920ms")
            .And.Contain("last phase Apply; caller canceled True");
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception)));
    }
}
