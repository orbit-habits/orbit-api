using System.Collections.Concurrent;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Npgsql.EntityFrameworkCore.PostgreSQL;
using Orbit.Api.Extensions;
using Orbit.Domain.Entities;
using Orbit.Infrastructure.Migrations;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Tests.Persistence;

internal static class PostgresTestDatabase
{
    internal const string ConnectionVariable = "ORBIT_POSTGRES_TEST_CONNECTION";

    private const string TemplatePrefix = "orbit_template_";
    private static readonly string Run = $"{TemplatePrefix}{Guid.NewGuid():N}";
    private static readonly Lazy<Task<NpgsqlConnection>> Owner = new(OpenOwnerAsync);
    private static readonly ConcurrentDictionary<string, Lazy<Task<string>>> Templates = new();
    private static int _templateCount;

    /// <summary>Uses the user columns available during the AI rename while retaining the CLR model for EF reads and writes.</summary>
    internal static OrbitDbContext OpenAiRenameUserContext(OrbitDbContext database) =>
        new AiRenameUserContext(new DbContextOptionsBuilder<OrbitDbContext>()
            .UseNpgsql(database.Database.GetDbConnection()).Options);

    private sealed class AiRenameUserContext(DbContextOptions<OrbitDbContext> options) : OrbitDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            var historicalUser = new RemoveAiChangePlanFlag().TargetModel.FindEntityType(typeof(User).FullName!)!;
            var user = modelBuilder.Entity<User>();
            foreach (var property in user.Metadata.GetProperties().ToArray())
                if (historicalUser.FindProperty(property.Name) is null)
                    user.Ignore(property.Name);
        }
    }

    /// <summary>
    /// Creates the database of one test as a copy of a template that ran the migrations one time in this process.
    /// A run of all the migrations takes seconds, and a copy takes a fraction of one second.
    /// </summary>
    internal static async Task CreateAsync(string connectionString, string? targetMigration = null)
    {
        var template = await TemplateAsync(targetMigration);
        var database = new NpgsqlConnectionStringBuilder(connectionString).Database;
        await using var connection = new NpgsqlConnection(ServerConnection().ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"CREATE DATABASE \"{database}\" TEMPLATE \"{template}\"", connection);
        await command.ExecuteNonQueryAsync();
    }

    internal static async Task WithDatabase(Func<OrbitDbContext, Task> operation, string? targetMigration = null)
    {
        var connection = ServerConnection($"orbit_oauth_test_{Guid.NewGuid():N}").ConnectionString;
        await using var provider = DatabaseServices(connection);
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrbitDbContext>();
        var strategy = db.Database.CreateExecutionStrategy().Should().BeOfType<NpgsqlRetryingExecutionStrategy>().Subject;
        strategy.MaxRetryCount.Should().Be(3);
        strategy.MaxRetryDelay.Should().Be(TimeSpan.FromSeconds(5));

        try
        {
            await CreateAsync(connection, targetMigration);
            await operation(db);
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
        }
    }

    private static NpgsqlConnectionStringBuilder ServerConnection(string? database = null)
    {
        var connection = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable(ConnectionVariable)) { Pooling = false };
        connection.Database = database ?? connection.Database ?? "postgres";
        return connection;
    }

    /// <summary>A template that fails is not kept, so it fails one test and the next test makes a new one.</summary>
    private static async Task<string> TemplateAsync(string? targetMigration)
    {
        var target = targetMigration ?? "";
        var template = Templates.GetOrAdd(target, _ => new Lazy<Task<string>>(() => CreateTemplateAsync(targetMigration)));
        try
        {
            return await template.Value;
        }
        catch
        {
            Templates.TryRemove(KeyValuePair.Create(target, template));
            throw;
        }
    }

    private static ServiceProvider DatabaseServices(string connectionString)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = connectionString
        });
        builder.Services.AddHttpContextAccessor();
        builder.AddOrbitDatabase();
        return builder.Services.BuildServiceProvider();
    }

    private static async Task<string> CreateTemplateAsync(string? targetMigration)
    {
        await Owner.Value;
        var template = $"{Run}_{Interlocked.Increment(ref _templateCount)}";
        await using var provider = DatabaseServices(ServerConnection(template).ConnectionString);
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<OrbitDbContext>().GetService<IMigrator>().MigrateAsync(targetMigration);
        return template;
    }

    /// <summary>
    /// Holds one connection with the name of this run until the process ends, and drops the templates of the runs that have none.
    /// The test host gives no reliable moment at its end to drop its own templates.
    /// </summary>
    private static async Task<NpgsqlConnection> OpenOwnerAsync()
    {
        var connection = ServerConnection();
        connection.ApplicationName = Run;
        var owner = new NpgsqlConnection(connection.ConnectionString);
        await owner.OpenAsync();
        var abandoned = new List<string>();
        await using (var command = new NpgsqlCommand(
            """
            SELECT template.datname FROM pg_database template
            WHERE starts_with(template.datname, @prefix) AND NOT EXISTS (
                SELECT 1 FROM pg_stat_activity run
                WHERE starts_with(run.application_name, @prefix) AND starts_with(template.datname, run.application_name))
            """, owner))
        {
            command.Parameters.AddWithValue("prefix", TemplatePrefix);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) abandoned.Add(reader.GetString(0));
        }

        foreach (var template in abandoned) await TryDropAsync(template, owner);

        return owner;
    }

    /// <summary>
    /// Returns false when another client or another role holds the template. It costs only disk space, so the tests go on.
    /// </summary>
    private static async Task<bool> TryDropAsync(string template, NpgsqlConnection owner)
    {
        await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{template}\"", owner);
        try
        {
            await drop.ExecuteNonQueryAsync();
            return true;
        }
        catch (PostgresException)
        {
            return false;
        }
    }
}

internal sealed class PostgresFactAttribute : FactAttribute
{
    public PostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(PostgresTestDatabase.ConnectionVariable)))
            Skip = $"Set {PostgresTestDatabase.ConnectionVariable} to a disposable PostgreSQL server with database creation permission.";
    }
}

internal sealed class PostgresTheoryAttribute : TheoryAttribute
{
    public PostgresTheoryAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(PostgresTestDatabase.ConnectionVariable)))
            Skip = $"Set {PostgresTestDatabase.ConnectionVariable} to a disposable PostgreSQL server with database creation permission.";
    }
}
