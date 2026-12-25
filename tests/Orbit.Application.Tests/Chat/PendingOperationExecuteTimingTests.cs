using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Tests.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Services;

namespace Orbit.Application.Tests.Chat;

public class PendingOperationExecuteTimingTests
{
    [Theory]
    [InlineData(2999, LogLevel.Debug)]
    [InlineData(3000, LogLevel.Warning)]
    public void Timing_LogsAWarningOnlyFromThreeSeconds(int milliseconds, LogLevel expected)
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

    private sealed class PreviewRecorder(IPendingOperationChangePreviewer inner, List<string> built)
        : IPendingOperationChangePreviewer
    {
        public Task<Result<PendingOperationChangePreview?>> PreviewAsync(Guid userId, string operationId, JsonElement arguments,
            CancellationToken cancellationToken = default, AgentClientContext? clientContext = null)
        {
            built.Add(operationId);
            return inner.PreviewAsync(userId, operationId, arguments, cancellationToken, clientContext);
        }
    }

    private sealed class SucceedingTool(string name) : IAiTool, ITransactionalAiTool
    {
        public string Name => name;
        public string Description => name;
        public object GetParameterSchema() => new
        {
            type = "object",
            properties = new
            {
                updates = new
                {
                    type = "object",
                    properties = new { title = new { type = "string" }, description = new { type = "string" } }
                },
                items = new
                {
                    type = "array",
                    items = new
                    {
                        type = "object",
                        properties = new
                        {
                            habit_id = new { type = "string" },
                            updates = new { type = "object", properties = new { title = new { type = "string" } } }
                        }
                    }
                }
            }
        };
        public Task<ToolResult> ExecuteAsync(JsonElement args, Guid userId, CancellationToken ct) =>
            Task.FromResult(new ToolResult(true));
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
