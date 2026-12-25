using System.Globalization;
using System.Reflection;
using FluentAssertions;
using Hangfire;
using Hangfire.Common;
using Hangfire.PostgreSql;
using Hangfire.PostgreSql.Factories;
using Hangfire.States;
using Hangfire.Storage;
using Hangfire.Storage.Monitoring;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Orbit.Infrastructure.BackgroundJobs;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Tests.Persistence;

namespace Orbit.Infrastructure.Tests.BackgroundJobs;

public sealed class HangfireHistoryRetentionJobTests
{
    private static readonly DateTime NowAtUtc = new(2030, 6, 15, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Run_ThirtyOneAndTwentyNineDayFailures_OnlyOldFailureExpires()
    {
        var storage = Substitute.For<JobStorage>();
        var monitor = Substitute.For<IMonitoringApi>();
        var connection = Substitute.For<IStorageConnection>();
        var transaction = Substitute.For<IWriteOnlyTransaction>();
        var jobs = Substitute.For<IBackgroundJobClient>();
        storage.GetMonitoringApi().Returns(monitor);
        storage.GetConnection().Returns(connection);
        connection.CreateWriteTransaction().Returns(transaction);
        connection.GetStateData("old").Returns(new StateData { Name = DeletedState.StateName });
        jobs.ChangeState("old", Arg.Any<DeletedState>(), FailedState.StateName).Returns(true);
        monitor.FailedJobs(0, 500).Returns(new JobList<FailedJobDto>([
            new("old", new FailedJobDto { FailedAt = NowAtUtc.AddDays(-31) }),
            new("recent", new FailedJobDto { FailedAt = NowAtUtc.AddDays(-29) })]));
        var job = new HangfireHistoryRetentionJob(storage, jobs, new Clock());

        await job.RunAsync(default);

        jobs.Received(1).ChangeState("old", Arg.Any<DeletedState>(), FailedState.StateName);
        jobs.DidNotReceive().ChangeState("recent", Arg.Any<IState>(), Arg.Any<string>());
        transaction.Received(1).ExpireJob("old", TimeSpan.Zero);
        transaction.Received(1).Commit();
    }

    [Fact]
    public async Task Run_Canceled_DoesNotReadStorage()
    {
        var storage = Substitute.For<JobStorage>();
        var job = new HangfireHistoryRetentionJob(storage, Substitute.For<IBackgroundJobClient>(), new Clock());
        var run = () => job.RunAsync(new CancellationToken(true));
        await run.Should().ThrowAsync<OperationCanceledException>();
        storage.DidNotReceive().GetConnection();
    }

    [PostgresTheory]
    [InlineData("Succeeded")]
    [InlineData("Deleted")]
    public Task FinishedJob_ExpiresOneDayAfterItFinishes(string finalState) => PostgresTestDatabase.WithDatabase(async database =>
    {
        using var services = RegisteredServices(database);
        var jobs = services.GetRequiredService<IBackgroundJobClient>();
        var id = jobs.Enqueue(() => Console.WriteLine());
        (await ExpiryAsync(database, id)).Should().BeNull();
        var beforeAtUtc = await DatabaseTimeAsync(database);

        jobs.ChangeState(id, finalState == "Succeeded" ? new SucceededState(null, 0, 0) : new DeletedState()).Should().BeTrue();

        var afterAtUtc = await DatabaseTimeAsync(database);
        (await ExpiryAsync(database, id)).Should().BeOnOrAfter(beforeAtUtc.AddDays(1)).And.BeOnOrBefore(afterAtUtc.AddDays(1));
    });

    [PostgresFact]
    public Task FailedJobs_TwentyNineDaysOldStaysAndThirtyOneDaysOldLeaves() => PostgresTestDatabase.WithDatabase(async database =>
    {
        using var services = RegisteredServices(database);
        var old = await FailJobAsync(services, database, DateTime.UtcNow.AddDays(-31));
        var recent = await FailJobAsync(services, database, DateTime.UtcNow.AddDays(-29));
        (await JobStatesAsync(database)).Should().Equal($"{old} Failed", $"{recent} Failed");

        await services.GetRequiredService<HangfireHistoryRetentionJob>().RunAsync(default);
        RemoveExpiredRows(database);

        (await JobStatesAsync(database)).Should().Equal($"{recent} Failed");
        (await ExpiryAsync(database, recent)).Should().BeNull();
    });

    /// <summary>
    /// Builds the storage through the production registration. Hangfire keeps the logger factory of the container
    /// in a static field that outlives this test, so the container has none.
    /// </summary>
    private static ServiceProvider RegisteredServices(OrbitDbContext database)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration["ConnectionStrings:DefaultConnection"] = database.Database.GetConnectionString();
        typeof(Orbit.Api.Extensions.ServiceCollectionExtensions)
            .GetMethod("AddBackgroundServices", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [builder]);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.RemoveAll<ILoggerFactory>();
        return builder.Services.BuildServiceProvider();
    }

    private static async Task<string> FailJobAsync(IServiceProvider services, OrbitDbContext database, DateTime failedAtUtc)
    {
        var jobs = services.GetRequiredService<IBackgroundJobClient>();
        var id = jobs.Enqueue(() => Console.WriteLine());
        using (var connection = services.GetRequiredService<JobStorage>().GetConnection())
            connection.SetJobParameter(id, "RetryCount", "10");
        jobs.ChangeState(id, new FailedState(new InvalidOperationException("probe"))).Should().BeTrue();
        var failedAt = JobHelper.SerializeDateTime(failedAtUtc);
        await database.Database.ExecuteSqlAsync($"""
            UPDATE hangfire.state SET data = data || jsonb_build_object('FailedAt', {failedAt}::text)
            WHERE jobid = {JobKey(id)} AND name = 'Failed'
            """);
        return id;
    }

    private static void RemoveExpiredRows(OrbitDbContext database)
    {
        var options = new PostgreSqlStorageOptions { SchemaName = "hangfire", JobExpirationCheckInterval = TimeSpan.FromMilliseconds(1) };
        var storage = new PostgreSqlStorage(new NpgsqlConnectionFactory(database.Database.GetConnectionString()!, options), options);
#pragma warning disable CS0618
        storage.GetComponents().Single(component => component.ToString() == "SQL Records Expiration Manager").Execute(CancellationToken.None);
#pragma warning restore CS0618
    }

    private static Task<List<string>> JobStatesAsync(OrbitDbContext database) => database.Database
        .SqlQuery<string>($"SELECT id || ' ' || statename AS \"Value\" FROM hangfire.job ORDER BY id").ToListAsync();

    private static Task<DateTime?> ExpiryAsync(OrbitDbContext database, string id) => database.Database
        .SqlQuery<DateTime?>($"SELECT expireat AS \"Value\" FROM hangfire.job WHERE id = {JobKey(id)}").SingleAsync();

    private static Task<DateTime> DatabaseTimeAsync(OrbitDbContext database) => database.Database
        .SqlQuery<DateTime>($"SELECT NOW() AS \"Value\"").SingleAsync();

    private static long JobKey(string id) => long.Parse(id, CultureInfo.InvariantCulture);

    private sealed class Clock : TimeProvider { public override DateTimeOffset GetUtcNow() => new(NowAtUtc); }
}
