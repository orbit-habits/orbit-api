using System.Data.Common;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Tests.Persistence;

public class SlowQueryCommandInterceptorTests
{
    [Fact]
    public void ThreeSlowCommands_InOneRequest_WriteOneSummaryWithCountThree()
    {
        var logger = new RecordingLogger<SlowQueryCommandInterceptor>();
        var interceptor = new SlowQueryCommandInterceptor(logger, new DatabaseConnectionSettings { SlowQueryThresholdMilliseconds = 100 });
        using (SlowQueryCommandInterceptor.BeginRequest())
            for (var i = 0; i < 3; i++) interceptor.LogIfSlow(TimeSpan.FromMilliseconds(250));
        logger.Entries.Should().ContainSingle().Which.Should().Be(LogLevel.Warning);
        logger.Messages.Should().ContainSingle().Which.Should().Contain("3 slow database commands");
        logger.Messages.Should().NotContain(message => message.Contains("SELECT", StringComparison.Ordinal));
    }

    [Fact]
    public void LogIfSlow_WhenDurationExceedsThreshold_LogsSingleWarning()
    {
        var logger = new RecordingLogger<SlowQueryCommandInterceptor>();
        var interceptor = new SlowQueryCommandInterceptor(
            logger, new DatabaseConnectionSettings { SlowQueryThresholdMilliseconds = 100 });

        interceptor.LogIfSlow(TimeSpan.FromMilliseconds(250));

        logger.Entries.Should().ContainSingle().Which.Should().Be(LogLevel.Warning);
    }

    [Fact]
    public void LogIfSlow_WhenDurationBelowThreshold_DoesNotLog()
    {
        var logger = new RecordingLogger<SlowQueryCommandInterceptor>();
        var interceptor = new SlowQueryCommandInterceptor(
            logger, new DatabaseConnectionSettings { SlowQueryThresholdMilliseconds = 100 });

        interceptor.LogIfSlow(TimeSpan.FromMilliseconds(50));

        logger.Entries.Should().BeEmpty();
    }

    [Fact]
    public void LogIfSlow_WhenDurationEqualsThreshold_LogsWarning()
    {
        var logger = new RecordingLogger<SlowQueryCommandInterceptor>();
        var interceptor = new SlowQueryCommandInterceptor(
            logger, new DatabaseConnectionSettings { SlowQueryThresholdMilliseconds = 100 });

        interceptor.LogIfSlow(TimeSpan.FromMilliseconds(100));

        logger.Entries.Should().ContainSingle();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MeasureCommands_TotalsAFailedAndACanceledCommand(bool isAsync)
    {
        var interceptor = new SlowQueryCommandInterceptor(
            new RecordingLogger<SlowQueryCommandInterceptor>(), new DatabaseConnectionSettings());
        using var database = new SqliteOrbitDbContextFactory(interceptor, new CancelingInterceptor());
        var totals = SlowQueryCommandInterceptor.MeasureCommands();

        await FluentActions.Awaiting(() => RunAsync("DELETE FROM Missing")).Should().ThrowAsync<SqliteException>();
        totals.Count.Should().Be(1);
        var failed = totals.Milliseconds;
        failed.Should().BePositive();

        await FluentActions.Awaiting(() => RunAsync("SELECT 'cancel'")).Should().ThrowAsync<OperationCanceledException>();
        totals.Count.Should().Be(2);
        totals.Milliseconds.Should().BeGreaterThan(failed);

        async Task RunAsync(string sql)
        {
            if (isAsync) await database.Context.Database.ExecuteSqlRawAsync(sql);
            else database.Context.Database.ExecuteSqlRaw(sql);
        }
    }

    private sealed class CancelingInterceptor : DbCommandInterceptor
    {
        public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result) =>
            command.CommandText.Contains("cancel") ? throw new OperationCanceledException() : result;

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            new(NonQueryExecuting(command, eventData, result));
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<LogLevel> Entries { get; } = [];
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Entries.Add(logLevel);
            Messages.Add(formatter(state, exception));
        }
    }
}
