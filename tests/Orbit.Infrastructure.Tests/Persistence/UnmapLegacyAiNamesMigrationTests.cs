using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using NSubstitute;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Migrations;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Tests.Persistence;

/// <summary>
/// The third stage of the AI rename: the API reads and writes only the new names, and the migration drops the triggers that kept
/// the previous names equal. The previous columns and the previous table stay for the instances of the earlier release.
/// </summary>
public class UnmapLegacyAiNamesMigrationTests
{
    private const string Id = "20261227011638_UnmapLegacyAiNames";
    private const string BeforeUnmap = "20261227004146_RemoveAiChangePlanFlag";
    private const string Postgres = "Npgsql.EntityFrameworkCore.PostgreSQL";
    private const string Sqlite = "Microsoft.EntityFrameworkCore.Sqlite";

    private static readonly string[] Drops =
    [
        """DROP TRIGGER IF EXISTS "NormalizeProactiveAstraEnabledOnWrite" ON "Users";""",
        """DROP FUNCTION IF EXISTS "NormalizeUsersProactiveAstraEnabled"();""",
        """DROP TRIGGER IF EXISTS sync_users_ai_columns_expand_on_write ON "Users";""",
        """DROP FUNCTION IF EXISTS sync_users_ai_columns_expand();""",
        """DROP TRIGGER IF EXISTS mirror_issued_blocks_to_ai_on_write ON "IssuedAstraBlocks";""",
        """DROP FUNCTION IF EXISTS mirror_issued_blocks_to_ai();""",
        """DROP TRIGGER IF EXISTS mirror_issued_blocks_from_ai_on_write ON "IssuedAiBlocks";""",
        """DROP FUNCTION IF EXISTS mirror_issued_blocks_from_ai();""",
    ];

    private static readonly string[] DroppedTriggers =
    [
        "NormalizeProactiveAstraEnabledOnWrite", "sync_users_ai_columns_expand_on_write",
        "mirror_issued_blocks_to_ai_on_write", "mirror_issued_blocks_from_ai_on_write",
    ];

    private static readonly string[] DroppedFunctions =
    [
        "NormalizeUsersProactiveAstraEnabled", "sync_users_ai_columns_expand", "mirror_issued_blocks_to_ai", "mirror_issued_blocks_from_ai",
    ];

    [Fact]
    public void Up_DropsOnlyTheCompatibilityTriggersAndTheirFunctions()
    {
        var migration = new UnmapLegacyAiNames { ActiveProvider = Postgres };

        var operation = migration.UpOperations.Should().ContainSingle().Which.Should().BeOfType<SqlOperation>().Subject;
        operation.SuppressTransaction.Should().BeFalse();
        operation.Sql.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Should().Equal(["SET LOCAL lock_timeout = '5s';", .. Drops]);
        operation.Sql.Should().NotContain("COLUMN").And.NotContain("TABLE");
    }

    [Fact]
    public void Up_IsContractSqlThatNeedsTheDeploymentBarrier()
    {
        RollingMigrationGate.Check(Id, new UnmapLegacyAiNames { ActiveProvider = Postgres }.UpOperations)
            .Should().ContainSingle().Which.Should().Contain(nameof(SqlOperation)).And.Contain("deployment barrier");
    }

    [Fact]
    public void Sqlite_HasNoOperation()
    {
        var migration = new UnmapLegacyAiNames { ActiveProvider = Sqlite };

        migration.UpOperations.Should().BeEmpty();
        migration.DownOperations.Should().BeEmpty();
    }

    [Fact]
    public void Down_RecreatesEachDroppedObjectWithItsStageOneText()
    {
        var down = new UnmapLegacyAiNames { ActiveProvider = Postgres }.DownOperations.Cast<SqlOperation>().Select(op => op.Sql).ToArray();
        var expand = new ExpandAiNames { ActiveProvider = Postgres }.UpOperations.OfType<SqlOperation>().Select(op => op.Sql).ToArray();
        var normalize = new RestoreRequiredProactiveAstraPreference { ActiveProvider = Postgres }.UpOperations.OfType<SqlOperation>()
            .Select(op => op.Sql).First(sql => sql.Contains("\"NormalizeUsersProactiveAstraEnabled\"", StringComparison.Ordinal));

        down.Should().Equal(
            "SET LOCAL lock_timeout = '5s';",
            normalize,
            expand.Single(sql => sql.StartsWith("CREATE FUNCTION sync_users_ai_columns_expand()", StringComparison.Ordinal)),
            expand.Single(sql => sql.StartsWith("CREATE FUNCTION mirror_issued_blocks_to_ai()", StringComparison.Ordinal)),
            expand.Single(sql => sql.StartsWith("CREATE FUNCTION mirror_issued_blocks_from_ai()", StringComparison.Ordinal)));
    }

    [Fact]
    public void Model_MapsOnlyTheNewNames()
    {
        using var context = new OrbitDbContext(new DbContextOptionsBuilder<OrbitDbContext>().UseNpgsql("Host=unused;Database=unused").Options);
        var users = context.Model.FindEntityType(typeof(User))!;

        users.GetProperties().Select(property => property.GetColumnName())
            .Should().Contain(["ProactiveAiEnabled", "HasTriedAi"]).And.NotContain(["ProactiveAstraEnabled", "HasTriedAstra"]);
        users.GetProperties().Should().NotContain(property => property.IsShadowProperty() && property.Name.Contains("Astra"));
        context.Model.GetEntityTypes().Select(entity => entity.GetTableName()).Should().NotContain("IssuedAstraBlocks");
        context.Database.HasPendingModelChanges().Should().BeFalse();
    }

    [Fact]
    public async Task EfWrite_StoresOnlyTheNewNames()
    {
        var commands = new SqlRecorder();
        using var factory = new SqliteOrbitDbContextFactory(commands);
        var context = factory.Context;
        commands.Sql.Clear();
        var user = User.Create("Person", "person@example.com").Value;
        user.SetProactiveAiEnabled(false);
        context.Users.Add(user);
        await context.SaveChangesAsync();
        user.SetProactiveAiEnabled(true);
        user.MarkAiUsed();
        await context.SaveChangesAsync();

        context.ChangeTracker.Clear();
        var stored = await context.Users.SingleAsync(row => row.Id == user.Id);
        stored.ProactiveAiEnabled.Should().BeTrue();
        stored.HasTriedAi.Should().BeTrue();
        commands.Sql.Should().Contain(sql => sql.Contains("\"HasTriedAi\"", StringComparison.Ordinal))
            .And.OnlyContain(sql => !sql.Contains("Astra", StringComparison.Ordinal));
    }

    [PostgresFact]
    public Task Postgres_UpKeepsThePreviousColumnsAndStopsCopyingBetweenTheNames() => PostgresTestDatabase.WithDatabase(async db =>
    {
        var migrator = db.GetService<IMigrator>();
        var block = Guid.NewGuid();
        var before = User.Create("Before", "before@example.com").Value;
        await using var previous = PostgresTestDatabase.OpenAiRenameUserContext(db);
        previous.Users.Add(before);
        await previous.SaveChangesAsync();
        await InsertBlock(db, "IssuedAiBlocks", block, before.Id);
        (await Count(db, "IssuedAstraBlocks", block)).Should().Be(1, "the stage 1 schema still mirrors each block");

        await migrator.MigrateAsync();

        (await Scalar<int>(db, """
            SELECT count(*)::int AS "Value" FROM information_schema.columns
            WHERE table_name = 'Users' AND column_name IN ('ProactiveAstraEnabled', 'HasTriedAstra')
            """)).Should().Be(2);
        (await Scalar<string>(db, """SELECT coalesce(to_regclass('"IssuedAstraBlocks"')::text, 'none') AS "Value" """)).Should().NotBe("none");
        (await Count(db, "IssuedAstraBlocks", block)).Should().Be(1, "the migration keeps the stored rows of the previous table");
        (await Scalar<int>(db, $"""SELECT count(*)::int AS "Value" FROM pg_trigger WHERE tgname IN ({Quoted(DroppedTriggers)})""")).Should().Be(0);
        (await Scalar<int>(db, $"""SELECT count(*)::int AS "Value" FROM pg_proc WHERE proname IN ({Quoted(DroppedFunctions)})""")).Should().Be(0);
        (await Scalar<int>(db, """SELECT count(*)::int AS "Value" FROM pg_trigger WHERE tgname = 'NormalizeProactiveAiEnabledOnWrite'""")).Should().Be(1);

        db.ChangeTracker.Clear();
        var stored = await db.Users.SingleAsync(user => user.Id == before.Id);
        stored.SetProactiveAiEnabled(false);
        stored.MarkAiUsed();
        await db.SaveChangesAsync();
        (await ReadUserColumns(db, before.Id)).Should().Equal([false, true, true, false], "an API write reaches only the new names");

        var signup = User.Create("Signup", "signup@example.com").Value;
        signup.SetProactiveAiEnabled(false);
        signup.MarkAiUsed();
        var created = await new AuthUserStore(db, Substitute.For<IDisposableEmailDomains>()).UpsertAsync(signup, CancellationToken.None);
        await db.SaveChangesAsync();
        created.ProactiveAiEnabled.Should().BeFalse();
        (await ReadUserColumns(db, signup.Id)).Should().Equal([false, true, true, false], "the previous columns keep their defaults");

        await Sql(db, $"""UPDATE "Users" SET "ProactiveAstraEnabled" = FALSE, "HasTriedAstra" = TRUE WHERE "Id" = '{before.Id}'""");
        (await ReadUserColumns(db, before.Id)).Should().Equal([false, false, true, true], "an earlier release still writes the previous columns");
        await Sql(db, $"""UPDATE "Users" SET "ProactiveAiEnabled" = TRUE, "ProactiveAstraEnabled" = TRUE WHERE "Id" = '{before.Id}'""");
        (await ReadUserColumns(db, before.Id))[0].Should().BeTrue("an earlier release writes both names and reads the new one");

        var later = Guid.NewGuid();
        await InsertBlock(db, "IssuedAiBlocks", later, before.Id);
        (await Count(db, "IssuedAstraBlocks", later)).Should().Be(0);
        await Sql(db, $"""DELETE FROM "IssuedAiBlocks" WHERE "Id" = '{block}'""");
        (await Count(db, "IssuedAstraBlocks", block)).Should().Be(1);
    }, BeforeUnmap);

    [PostgresFact]
    public Task Postgres_DownRestoresTheStageOneTriggers() => PostgresTestDatabase.WithDatabase(async db =>
    {
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync();

        await migrator.MigrateAsync(BeforeUnmap);

        (await Scalar<int>(db, $"""SELECT count(*)::int AS "Value" FROM pg_trigger WHERE tgname IN ({Quoted(DroppedTriggers)})""")).Should().Be(4);
        (await Scalar<int>(db, $"""SELECT count(*)::int AS "Value" FROM pg_proc WHERE proname IN ({Quoted(DroppedFunctions)})""")).Should().Be(4);
        var user = User.Create("Person", "person@example.com").Value;
        await using var previous = PostgresTestDatabase.OpenAiRenameUserContext(db);
        previous.Users.Add(user);
        await previous.SaveChangesAsync();
        await Sql(db, $"""UPDATE "Users" SET "ProactiveAiEnabled" = FALSE WHERE "Id" = '{user.Id}'""");
        (await ReadUserColumns(db, user.Id)).Should().Equal(false, false, false, false);
        var block = Guid.NewGuid();
        await InsertBlock(db, "IssuedAiBlocks", block, user.Id);
        (await Count(db, "IssuedAstraBlocks", block)).Should().Be(1);

        await migrator.MigrateAsync();
        (await Scalar<int>(db, $"""SELECT count(*)::int AS "Value" FROM pg_trigger WHERE tgname IN ({Quoted(DroppedTriggers)})""")).Should().Be(0);
    });

    private static string Quoted(IEnumerable<string> names) => string.Join(", ", names.Select(name => $"'{name}'"));

    private static async Task<bool[]> ReadUserColumns(OrbitDbContext db, Guid id) =>
    [
        .. (await db.Database.SqlQueryRaw<string>("""
            SELECT concat_ws(',', "ProactiveAiEnabled", "ProactiveAstraEnabled", "HasTriedAi", "HasTriedAstra") AS "Value"
            FROM "Users" WHERE "Id" = {0}
            """, id).SingleAsync()).Split(",").Select(value => value == "t")
    ];

    private static Task InsertBlock(OrbitDbContext db, string table, Guid id, Guid userId) => Sql(db, $$"""
        INSERT INTO "{{table}}" ("Id", "UserId", "Form", "DefinitionJson", "CreatedAtUtc", "ExpiresAtUtc")
        VALUES ('{{id}}', '{{userId}}', 'choice', '{}', now(), now() + interval '1 day')
        """);

    private static Task<int> Count(OrbitDbContext db, string table, Guid id) =>
        Scalar<int>(db, $"""SELECT count(*)::int AS "Value" FROM "{table}" WHERE "Id" = '{id}'""");

    private static Task<T> Scalar<T>(OrbitDbContext db, string sql) => db.Database.SqlQueryRaw<T>(sql).SingleAsync();

    private static Task Sql(OrbitDbContext db, string sql) => db.Database.ExecuteSqlRawAsync(sql.Replace("{", "{{").Replace("}", "}}"));

    private sealed class SqlRecorder : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public List<string> Sql { get; } = [];

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Sql.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> NonQueryExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Sql.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }
}
