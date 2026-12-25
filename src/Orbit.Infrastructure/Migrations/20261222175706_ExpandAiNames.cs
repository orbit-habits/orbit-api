using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Orbit.Infrastructure.Migrations
{
    /// <summary>
    /// Adds each new name beside its previous one. Triggers keep both names equal while the previous release still runs, and
    /// <see cref="BackfillAiNames"/> copies the stored user values in keyed batches.
    /// https://docs.gitlab.com/development/database/avoiding_downtime_in_migrations
    /// </summary>
    public partial class ExpandAiNames : Migration
    {
        private const string Sqlite = "Microsoft.EntityFrameworkCore.Sqlite";
        private static readonly string[] BlockColumns =
        [
            "\"Id\"", "\"UserId\"", "\"Form\"", "\"DefinitionJson\"", "\"CreatedAtUtc\"", "\"ExpiresAtUtc\"", "\"AnsweredAtUtc\"",
            "\"InvalidatedAtUtc\"", "\"AnswerJson\"", "\"ResponseJson\"", "\"CommittedResponseJson\"", "\"ReservedAllowanceDate\"",
        ];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            var postgres = migrationBuilder.ActiveProvider != Sqlite;
            if (postgres)
                migrationBuilder.Sql("SET LOCAL lock_timeout = '5s';");

            migrationBuilder.AddColumn<bool>(
                name: "HasTriedAi",
                table: "Users",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "ProactiveAiEnabled",
                table: "Users",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.CreateTable(
                name: "IssuedAiBlocks",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    Form = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    DefinitionJson = table.Column<string>(type: "jsonb", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ExpiresAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    AnsweredAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    InvalidatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    AnswerJson = table.Column<string>(type: "jsonb", nullable: true),
                    ResponseJson = table.Column<string>(type: "text", nullable: true),
                    CommittedResponseJson = table.Column<string>(type: "text", nullable: true),
                    ReservedAllowanceDate = table.Column<DateOnly>(type: "date", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_IssuedAiBlocks", x => x.Id);
                    table.ForeignKey(
                        name: "FK_IssuedAiBlocks_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_IssuedAiBlocks_ExpiresAtUtc",
                table: "IssuedAiBlocks",
                column: "ExpiresAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_IssuedAiBlocks_UserId_CreatedAtUtc",
                table: "IssuedAiBlocks",
                columns: new[] { "UserId", "CreatedAtUtc" });

            // https://www.postgresql.org/docs/17/explicit-locking.html: the share row exclusive lock holds every block write of the previous release until the mirror triggers exist, so the copy misses no row.
            if (postgres)
                migrationBuilder.Sql("""LOCK TABLE "IssuedAstraBlocks" IN SHARE ROW EXCLUSIVE MODE;""");

            var columns = string.Join(", ", BlockColumns);
            migrationBuilder.Sql($"""INSERT INTO "IssuedAiBlocks" ({columns}) SELECT {columns} FROM "IssuedAstraBlocks";""");

            migrationBuilder.Sql("""
                INSERT INTO "AppConfigs" ("Key", "Value", "Description")
                SELECT 'AiGroundingEnforce', "Value", "Description" FROM "AppConfigs" WHERE "Key" = 'AstraGroundingEnforce'
                ON CONFLICT DO NOTHING;
                """);

            migrationBuilder.Sql("""
                INSERT INTO "AppFeatureFlags" ("Key", "Enabled", "PlanRequirement", "Description", "UpdatedAtUtc")
                SELECT 'ai_' || substr("Key", 7), "Enabled", "PlanRequirement", replace("Description", 'Astra', 'AI'), "UpdatedAtUtc"
                FROM "AppFeatureFlags" WHERE substr("Key", 1, 6) = 'astra_'
                ON CONFLICT DO NOTHING;
                """);

            migrationBuilder.Sql("""
                INSERT INTO "AppFeatureFlagAccounts" ("FlagKey", "UserId", "CreatedAtUtc")
                SELECT 'ai_' || substr("FlagKey", 7), "UserId", "CreatedAtUtc"
                FROM "AppFeatureFlagAccounts" WHERE substr("FlagKey", 1, 6) = 'astra_'
                ON CONFLICT DO NOTHING;
                """);

            if (!postgres) return;

            // https://www.postgresql.org/docs/17/sql-createtrigger.html: triggers of one event fire in name order, so each Normalize trigger runs before the sync.
            migrationBuilder.Sql("""
                CREATE FUNCTION "NormalizeUsersProactiveAiEnabled"() RETURNS trigger AS $normalize$
                BEGIN
                    NEW."ProactiveAiEnabled" := COALESCE(NEW."ProactiveAiEnabled", TRUE);
                    RETURN NEW;
                END;
                $normalize$ LANGUAGE plpgsql;

                CREATE TRIGGER "NormalizeProactiveAiEnabledOnWrite"
                BEFORE INSERT OR UPDATE ON "Users"
                FOR EACH ROW EXECUTE FUNCTION "NormalizeUsersProactiveAiEnabled"();
                """);

            migrationBuilder.Sql("""
                CREATE FUNCTION sync_users_ai_columns_expand() RETURNS trigger LANGUAGE plpgsql AS $sync$
                BEGIN
                    IF TG_OP = 'INSERT' THEN
                        NEW."ProactiveAiEnabled" := NEW."ProactiveAiEnabled" AND NEW."ProactiveAstraEnabled";
                        NEW."ProactiveAstraEnabled" := NEW."ProactiveAiEnabled";
                        NEW."HasTriedAi" := NEW."HasTriedAi" OR NEW."HasTriedAstra";
                        NEW."HasTriedAstra" := NEW."HasTriedAi";
                        RETURN NEW;
                    END IF;
                    IF NEW."ProactiveAstraEnabled" IS DISTINCT FROM OLD."ProactiveAstraEnabled"
                        AND NEW."ProactiveAiEnabled" IS NOT DISTINCT FROM OLD."ProactiveAiEnabled" THEN
                        NEW."ProactiveAiEnabled" := NEW."ProactiveAstraEnabled";
                    ELSIF NEW."ProactiveAiEnabled" IS DISTINCT FROM OLD."ProactiveAiEnabled"
                        AND NEW."ProactiveAstraEnabled" IS NOT DISTINCT FROM OLD."ProactiveAstraEnabled" THEN
                        NEW."ProactiveAstraEnabled" := NEW."ProactiveAiEnabled";
                    END IF;
                    IF NEW."HasTriedAstra" IS DISTINCT FROM OLD."HasTriedAstra"
                        AND NEW."HasTriedAi" IS NOT DISTINCT FROM OLD."HasTriedAi" THEN
                        NEW."HasTriedAi" := NEW."HasTriedAstra";
                    ELSIF NEW."HasTriedAi" IS DISTINCT FROM OLD."HasTriedAi"
                        AND NEW."HasTriedAstra" IS NOT DISTINCT FROM OLD."HasTriedAstra" THEN
                        NEW."HasTriedAstra" := NEW."HasTriedAi";
                    END IF;
                    RETURN NEW;
                END;
                $sync$;

                CREATE TRIGGER sync_users_ai_columns_expand_on_write
                BEFORE INSERT OR UPDATE ON "Users"
                FOR EACH ROW EXECUTE FUNCTION sync_users_ai_columns_expand();
                """);

            migrationBuilder.Sql(MirrorSql("mirror_issued_blocks_to_ai", "IssuedAstraBlocks", "IssuedAiBlocks"));
            migrationBuilder.Sql(MirrorSql("mirror_issued_blocks_from_ai", "IssuedAiBlocks", "IssuedAstraBlocks"));
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            if (migrationBuilder.ActiveProvider != Sqlite)
                migrationBuilder.Sql("""
                    SET LOCAL lock_timeout = '5s';
                    DROP TRIGGER IF EXISTS mirror_issued_blocks_to_ai_on_write ON "IssuedAstraBlocks";
                    DROP FUNCTION IF EXISTS mirror_issued_blocks_to_ai();
                    DROP TRIGGER IF EXISTS mirror_issued_blocks_from_ai_on_write ON "IssuedAiBlocks";
                    DROP FUNCTION IF EXISTS mirror_issued_blocks_from_ai();
                    DROP TRIGGER IF EXISTS sync_users_ai_columns_expand_on_write ON "Users";
                    DROP FUNCTION IF EXISTS sync_users_ai_columns_expand();
                    DROP TRIGGER IF EXISTS "NormalizeProactiveAiEnabledOnWrite" ON "Users";
                    DROP FUNCTION IF EXISTS "NormalizeUsersProactiveAiEnabled"();
                    """);

            migrationBuilder.Sql("""
                DELETE FROM "AppFeatureFlagAccounts" WHERE substr("FlagKey", 1, 3) = 'ai_' AND EXISTS (
                    SELECT 1 FROM "AppFeatureFlagAccounts" AS legacy
                    WHERE legacy."FlagKey" = 'astra_' || substr("AppFeatureFlagAccounts"."FlagKey", 4)
                        AND legacy."UserId" = "AppFeatureFlagAccounts"."UserId");
                DELETE FROM "AppFeatureFlags" WHERE substr("Key", 1, 3) = 'ai_' AND EXISTS (
                    SELECT 1 FROM "AppFeatureFlags" AS legacy WHERE legacy."Key" = 'astra_' || substr("AppFeatureFlags"."Key", 4));
                """);
            migrationBuilder.Sql("""DELETE FROM "AppConfigs" WHERE "Key" = 'AiGroundingEnforce';""");

            migrationBuilder.DropTable(
                name: "IssuedAiBlocks");

            migrationBuilder.DropColumn(
                name: "HasTriedAi",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "ProactiveAiEnabled",
                table: "Users");
        }

        /// <summary>
        /// Copies each direct write of one block table to the other. A mirrored write runs at trigger depth 2, so it never mirrors back.
        /// https://www.postgresql.org/docs/17/functions-info.html
        /// </summary>
        private static string MirrorSql(string function, string source, string target)
        {
            var columns = string.Join(", ", BlockColumns);
            var values = string.Join(", ", BlockColumns.Select(column => "NEW." + column));
            var updates = string.Join(", ", BlockColumns.Skip(1).Select(column => $"{column} = EXCLUDED.{column}"));
            return $"""
                CREATE FUNCTION {function}() RETURNS trigger LANGUAGE plpgsql AS $mirror$
                BEGIN
                    IF pg_trigger_depth() = 1 THEN
                        IF TG_OP = 'DELETE' THEN
                            DELETE FROM "{target}" WHERE "Id" = OLD."Id";
                        ELSE
                            INSERT INTO "{target}" ({columns}) VALUES ({values})
                            ON CONFLICT ("Id") DO UPDATE SET {updates};
                        END IF;
                    END IF;
                    RETURN NULL;
                END;
                $mirror$;

                CREATE TRIGGER {function}_on_write
                AFTER INSERT OR UPDATE OR DELETE ON "{source}"
                FOR EACH ROW EXECUTE FUNCTION {function}();
                """;
        }
    }
}
