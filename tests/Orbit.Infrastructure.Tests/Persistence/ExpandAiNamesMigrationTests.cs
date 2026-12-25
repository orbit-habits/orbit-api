using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Orbit.Domain.Entities;
using Orbit.Infrastructure.Migrations;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Tests.Persistence;

/// <summary>
/// The expand stage of the AI rename: each new name lives beside its previous one, and a release that knows only the previous
/// names keeps reading and writing them while the new release runs.
/// </summary>
public class ExpandAiNamesMigrationTests
{
    private const string Previous = "20261219165411_AddFirstHabitNudgeSentAt";
    private const string Expand = "20261222175706_ExpandAiNames";
    private const string Backfill = "20261222175959_BackfillAiNames";
    private const string Postgres = "Npgsql.EntityFrameworkCore.PostgreSQL";
    private static MigrationLockPolicy Policy => new("20261101210800_PersistServerConversations", "applied in production before this gate", []);

    [Theory]
    [InlineData(typeof(ExpandAiNames), Expand)]
    [InlineData(typeof(BackfillAiNames), Backfill)]
    public void Up_NeedsNoDeploymentBarrierAndMeetsTheLockRules(Type type, string id)
    {
        var migration = (Migration)Activator.CreateInstance(type)!;
        migration.ActiveProvider = Postgres;

        migration.UpOperations.Where(operation => operation is DropColumnOperation or DropTableOperation
            or RenameTableOperation or RenameColumnOperation or AlterColumnOperation or DeleteDataOperation or InsertDataOperation)
            .Should().BeEmpty();
        RollingMigrationGate.Check(id, migration.UpOperations).Should().BeEmpty();
        MigrationLockGate.Check(id, migration.UpOperations, Policy).Should().BeEmpty();
    }

    [Fact]
    public void Model_MapsTheNewNamesAndKeepsThePreviousColumnsAsShadowProperties()
    {
        using var context = new OrbitDbContext(new DbContextOptionsBuilder<OrbitDbContext>().UseNpgsql("Host=unused;Database=unused").Options);
        var users = context.Model.FindEntityType(typeof(User))!;

        users.FindProperty(nameof(User.ProactiveAiEnabled))!.GetColumnName().Should().Be("ProactiveAiEnabled");
        users.FindProperty(nameof(User.HasTriedAi))!.GetColumnName().Should().Be("HasTriedAi");
        users.FindProperty(LegacyUserColumns.ProactiveAiEnabled)!.IsShadowProperty().Should().BeTrue();
        users.FindProperty(LegacyUserColumns.HasTriedAi)!.IsShadowProperty().Should().BeTrue();
        context.Model.FindEntityType(typeof(IssuedAiBlock))!.GetTableName().Should().Be("IssuedAiBlocks");
        context.Database.HasPendingModelChanges().Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EfWrite_StoresTheSameValueInTheNewAndThePreviousColumn(bool enabled)
    {
        using var factory = new SqliteOrbitDbContextFactory();
        var context = factory.Context;
        var user = User.Create("Person", "person@example.com").Value;
        user.SetProactiveAiEnabled(!enabled);
        context.Users.Add(user);
        await context.SaveChangesAsync();
        (await ReadUserColumnsSqlite(context, user.Id)).Should().Equal(!enabled, !enabled, false, false);

        user.SetProactiveAiEnabled(enabled);
        user.MarkAiUsed();
        await context.SaveChangesAsync();

        (await ReadUserColumnsSqlite(context, user.Id)).Should().Equal(enabled, enabled, true, true);
    }

    [PostgresFact]
    public Task Postgres_UpCopiesEveryValueAndKeepsBothNamesEqualDuringTheOverlap() => PostgresTestDatabase.WithDatabase(async db =>
    {
        var migrator = db.GetService<IMigrator>();
        var quiet = User.Create("Quiet", "quiet@example.com").Value;
        var tried = User.Create("Tried", "tried@example.com").Value;
        db.Users.AddRange(quiet, tried);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await migrator.MigrateAsync(Previous);

        await Sql(db, $"""UPDATE "Users" SET "ProactiveAstraEnabled" = FALSE WHERE "Id" = '{quiet.Id}'""");
        await Sql(db, $"""UPDATE "Users" SET "HasTriedAstra" = TRUE WHERE "Id" = '{tried.Id}'""");
        var oldBlock = Guid.NewGuid();
        await InsertBlock(db, "IssuedAstraBlocks", oldBlock, quiet.Id);
        await Sql(db, """INSERT INTO "AppConfigs" ("Key", "Value", "Description") VALUES ('AstraGroundingEnforce', 'true', 'grounding')""");
        await Sql(db, """UPDATE "AppFeatureFlags" SET "Enabled" = TRUE WHERE "Key" = 'astra_conversation_recording'""");
        await Sql(db, """INSERT INTO "AppFeatureFlags" ("Key", "Enabled", "PlanRequirement", "Description", "UpdatedAtUtc") VALUES ('astra_parts_disabled', FALSE, 'Pro', 'Astra parts kill switch', now())""");
        await Sql(db, $"""INSERT INTO "AppFeatureFlagAccounts" ("FlagKey", "UserId", "CreatedAtUtc") VALUES ('astra_parts_disabled', '{tried.Id}', now())""");

        await migrator.MigrateAsync();

        (await ReadUserColumns(db, quiet.Id)).Should().Equal(false, false, false, false);
        (await ReadUserColumns(db, tried.Id)).Should().Equal(true, true, true, true);
        (await Count(db, "IssuedAiBlocks", oldBlock)).Should().Be(1);
        (await Scalar<string>(db, """SELECT "Value" AS "Value" FROM "AppConfigs" WHERE "Key" = 'AiGroundingEnforce'""")).Should().Be("true");
        (await Scalar<string>(db, """SELECT "Enabled"::text || '|' || coalesce("PlanRequirement", '') || '|' || "Description" AS "Value" FROM "AppFeatureFlags" WHERE "Key" = 'ai_parts_disabled'"""))
            .Should().Be("false|Pro|AI parts kill switch");
        (await Scalar<bool>(db, """SELECT "Enabled" AS "Value" FROM "AppFeatureFlags" WHERE "Key" = 'ai_conversation_recording'""")).Should().BeTrue();
        (await Scalar<string>(db, """SELECT "Description" AS "Value" FROM "AppFeatureFlags" WHERE "Key" = 'ai_eval_trace'""")).Should().Be("Opt-in tool-call traces for AI evaluation accounts");
        (await Scalar<int>(db, $"""SELECT count(*)::int AS "Value" FROM "AppFeatureFlagAccounts" WHERE "FlagKey" = 'ai_parts_disabled' AND "UserId" = '{tried.Id}'""")).Should().Be(1);
        (await Scalar<int>(db, """SELECT count(*)::int AS "Value" FROM "AppFeatureFlags" WHERE "Key" IN ('astra_parts_disabled', 'astra_conversation_recording', 'astra_eval_trace')""")).Should().Be(3);

        await Sql(db, $"""UPDATE "Users" SET "ProactiveAstraEnabled" = TRUE WHERE "Id" = '{quiet.Id}'""");
        (await ReadUserColumns(db, quiet.Id)).Should().Equal([true, true, false, false], "a previous release writes only the previous column");
        await Sql(db, $"""UPDATE "Users" SET "ProactiveAiEnabled" = FALSE WHERE "Id" = '{quiet.Id}'""");
        (await ReadUserColumns(db, quiet.Id)).Should().Equal([false, false, false, false], "a write of the new column alone reaches the previous column");
        await Sql(db, $"""UPDATE "Users" SET "ProactiveAiEnabled" = TRUE, "ProactiveAstraEnabled" = TRUE, "HasTriedAi" = TRUE, "HasTriedAstra" = TRUE WHERE "Id" = '{quiet.Id}'""");
        (await ReadUserColumns(db, quiet.Id)).Should().Equal([true, true, true, true], "a write of both columns stores what it wrote");
        await Sql(db, $"""UPDATE "Users" SET "ProactiveAiEnabled" = NULL WHERE "Id" = '{quiet.Id}'""");
        (await ReadUserColumns(db, quiet.Id))[0].Should().BeTrue("the normalize trigger stores TRUE for a NULL");

        db.ChangeTracker.Clear();
        var stored = await db.Users.SingleAsync(user => user.Id == tried.Id);
        stored.SetProactiveAiEnabled(false);
        await db.SaveChangesAsync();
        (await ReadUserColumns(db, tried.Id)).Should().Equal([false, false, true, true], "the API writes both names");

        var previousRelease = Guid.NewGuid();
        await Sql(db, $"""
            CREATE TEMP TABLE previous_release_user AS SELECT * FROM "Users" WHERE "Id" = '{quiet.Id}';
            ALTER TABLE previous_release_user DROP COLUMN "HasTriedAi", DROP COLUMN "ProactiveAiEnabled";
            UPDATE previous_release_user SET "Id" = '{previousRelease}', "Email" = 'previous@example.com', "ReferralCode" = NULL,
                "PublicProfileSlug" = NULL, "ProactiveAstraEnabled" = FALSE, "HasTriedAstra" = TRUE;
            DO $insert$
            DECLARE previous_columns text;
            BEGIN
                SELECT string_agg(quote_ident(attname), ', ' ORDER BY attnum) INTO previous_columns FROM pg_attribute
                WHERE attrelid = 'previous_release_user'::regclass AND attnum > 0 AND NOT attisdropped;
                EXECUTE format('INSERT INTO "Users" (%1$s) SELECT %1$s FROM previous_release_user', previous_columns);
            END $insert$;
            """);
        (await ReadUserColumns(db, previousRelease)).Should().Equal([false, false, true, true], "an insert that names only the previous columns reaches the new ones");

        var newBlock = Guid.NewGuid();
        await InsertBlock(db, "IssuedAstraBlocks", newBlock, tried.Id);
        (await Count(db, "IssuedAiBlocks", newBlock)).Should().Be(1);
        await Sql(db, $$"""UPDATE "IssuedAstraBlocks" SET "AnswerJson" = '{"a":1}' WHERE "Id" = '{{newBlock}}'""");
        (await Scalar<string>(db, $"""SELECT "AnswerJson"::text AS "Value" FROM "IssuedAiBlocks" WHERE "Id" = '{newBlock}'""")).Should().Be("""{"a": 1}""");
        await Sql(db, $"""DELETE FROM "IssuedAstraBlocks" WHERE "Id" = '{newBlock}'""");
        (await Count(db, "IssuedAiBlocks", newBlock)).Should().Be(0);

        var apiBlock = Guid.NewGuid();
        await InsertBlock(db, "IssuedAiBlocks", apiBlock, tried.Id);
        (await Count(db, "IssuedAstraBlocks", apiBlock)).Should().Be(1);
        await Sql(db, $"""UPDATE "IssuedAiBlocks" SET "InvalidatedAtUtc" = now() WHERE "Id" = '{apiBlock}'""");
        (await Scalar<bool>(db, $"""SELECT "InvalidatedAtUtc" IS NOT NULL AS "Value" FROM "IssuedAstraBlocks" WHERE "Id" = '{apiBlock}'""")).Should().BeTrue();
        await Sql(db, $"""DELETE FROM "IssuedAiBlocks" WHERE "Id" = '{apiBlock}'""");
        (await Count(db, "IssuedAstraBlocks", apiBlock)).Should().Be(0);
        (await Scalar<int>(db, """SELECT (SELECT count(*) FROM "IssuedAiBlocks")::int - (SELECT count(*) FROM "IssuedAstraBlocks")::int AS "Value" """)).Should().Be(0);

        await Sql(db, $"""DELETE FROM "Users" WHERE "Id" = '{quiet.Id}'""");
        (await Count(db, "IssuedAiBlocks", oldBlock)).Should().Be(0);
        (await Count(db, "IssuedAstraBlocks", oldBlock)).Should().Be(0);
    });

    [PostgresFact]
    public Task Postgres_DownRemovesOnlyTheNewObjects() => PostgresTestDatabase.WithDatabase(async db =>
    {
        var migrator = db.GetService<IMigrator>();
        await Sql(db, """INSERT INTO "AppFeatureFlags" ("Key", "Enabled", "PlanRequirement", "Description", "UpdatedAtUtc") VALUES ('astra_parts_disabled', TRUE, NULL, 'parts', now())""");
        await migrator.MigrateAsync();
        var user = User.Create("Person", "person@example.com").Value;
        user.SetProactiveAiEnabled(false);
        db.Users.Add(user);
        await db.SaveChangesAsync();
        await InsertBlock(db, "IssuedAiBlocks", Guid.NewGuid(), user.Id);

        await migrator.MigrateAsync(Previous);

        (await Scalar<int>(db, """SELECT count(*)::int AS "Value" FROM information_schema.columns WHERE table_name = 'Users' AND column_name IN ('ProactiveAiEnabled', 'HasTriedAi')""")).Should().Be(0);
        (await Scalar<string>(db, """SELECT coalesce(to_regclass('"IssuedAiBlocks"')::text, 'none') AS "Value" """)).Should().Be("none");
        (await Scalar<int>(db, """SELECT count(*)::int AS "Value" FROM pg_trigger WHERE tgname = 'NormalizeProactiveAstraEnabledOnWrite'""")).Should().Be(1);
        (await Scalar<int>(db, """SELECT count(*)::int AS "Value" FROM pg_proc WHERE proname IN ('NormalizeUsersProactiveAiEnabled', 'sync_users_ai_columns_expand', 'mirror_issued_blocks_to_ai', 'mirror_issued_blocks_from_ai')""")).Should().Be(0);
        (await Scalar<bool>(db, $"""SELECT "ProactiveAstraEnabled" AS "Value" FROM "Users" WHERE "Id" = '{user.Id}'""")).Should().BeFalse();
        (await Scalar<int>(db, """SELECT count(*)::int AS "Value" FROM "IssuedAstraBlocks" """)).Should().Be(1);
        (await Scalar<int>(db, """SELECT count(*)::int AS "Value" FROM "AppFeatureFlags" WHERE "Key" LIKE 'ai!_%' ESCAPE '!' AND "Key" NOT IN ('ai_chat', 'ai_summary', 'ai_retrospective', 'ai_change_plan')""")).Should().Be(0);
        (await Scalar<bool>(db, """SELECT "Enabled" AS "Value" FROM "AppFeatureFlags" WHERE "Key" = 'astra_parts_disabled'""")).Should().BeTrue();

        await migrator.MigrateAsync();
        (await Scalar<bool>(db, $"""SELECT "ProactiveAiEnabled" AS "Value" FROM "Users" WHERE "Id" = '{user.Id}'""")).Should().BeFalse();
        (await Scalar<int>(db, """SELECT count(*)::int AS "Value" FROM "IssuedAiBlocks" """)).Should().Be(1);
    });

    private static async Task<bool[]> ReadUserColumns(OrbitDbContext db, Guid id) =>
    [
        .. (await db.Database.SqlQueryRaw<string>("""
            SELECT concat_ws(',', "ProactiveAiEnabled", "ProactiveAstraEnabled", "HasTriedAi", "HasTriedAstra") AS "Value"
            FROM "Users" WHERE "Id" = {0}
            """, id).SingleAsync()).Split(",").Select(value => value == "t")
    ];

    private static async Task<bool[]> ReadUserColumnsSqlite(OrbitDbContext db, Guid id)
    {
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = $"""SELECT "ProactiveAiEnabled", "ProactiveAstraEnabled", "HasTriedAi", "HasTriedAstra" FROM "Users" WHERE "Id" = '{id.ToString().ToUpperInvariant()}'""";
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        return [.. Enumerable.Range(0, 4).Select(column => Convert.ToBoolean(reader.GetValue(column)))];
    }

    private static Task InsertBlock(OrbitDbContext db, string table, Guid id, Guid userId) => Sql(db, $$"""
        INSERT INTO "{{table}}" ("Id", "UserId", "Form", "DefinitionJson", "CreatedAtUtc", "ExpiresAtUtc")
        VALUES ('{{id}}', '{{userId}}', 'choice', '{}', now(), now() + interval '1 day')
        """);

    private static Task<int> Count(OrbitDbContext db, string table, Guid id) =>
        Scalar<int>(db, $"""SELECT count(*)::int AS "Value" FROM "{table}" WHERE "Id" = '{id}'""");

    private static Task<T> Scalar<T>(OrbitDbContext db, string sql) => db.Database.SqlQueryRaw<T>(sql).SingleAsync();

    private static Task Sql(OrbitDbContext db, string sql) => db.Database.ExecuteSqlRawAsync(sql.Replace("{", "{{").Replace("}", "}}"));
}
