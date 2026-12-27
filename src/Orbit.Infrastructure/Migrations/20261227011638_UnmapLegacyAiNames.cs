using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Orbit.Infrastructure.Migrations
{
    /// <summary>
    /// Drops the triggers that kept the previous AI names equal to the new ones. Each running release writes the new names itself.
    /// The columns ProactiveAstraEnabled and HasTriedAstra and the table IssuedAstraBlocks stay, because an instance of the previous
    /// release still writes them during the deploy overlap. https://docs.gitlab.com/development/database/avoiding_downtime_in_migrations
    /// </summary>
    public partial class UnmapLegacyAiNames : Migration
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
            if (migrationBuilder.ActiveProvider == Sqlite) return;

            migrationBuilder.Sql("""
                SET LOCAL lock_timeout = '5s';
                DROP TRIGGER IF EXISTS "NormalizeProactiveAstraEnabledOnWrite" ON "Users";
                DROP FUNCTION IF EXISTS "NormalizeUsersProactiveAstraEnabled"();
                DROP TRIGGER IF EXISTS sync_users_ai_columns_expand_on_write ON "Users";
                DROP FUNCTION IF EXISTS sync_users_ai_columns_expand();
                DROP TRIGGER IF EXISTS mirror_issued_blocks_to_ai_on_write ON "IssuedAstraBlocks";
                DROP FUNCTION IF EXISTS mirror_issued_blocks_to_ai();
                DROP TRIGGER IF EXISTS mirror_issued_blocks_from_ai_on_write ON "IssuedAiBlocks";
                DROP FUNCTION IF EXISTS mirror_issued_blocks_from_ai();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            if (migrationBuilder.ActiveProvider == Sqlite) return;

            migrationBuilder.Sql("""SET LOCAL lock_timeout = '5s';""");

            migrationBuilder.Sql("""
                CREATE FUNCTION "NormalizeUsersProactiveAstraEnabled"() RETURNS trigger AS $normalize$
                BEGIN
                    NEW."ProactiveAstraEnabled" := COALESCE(NEW."ProactiveAstraEnabled", TRUE);
                    RETURN NEW;
                END;
                $normalize$ LANGUAGE plpgsql;

                CREATE TRIGGER "NormalizeProactiveAstraEnabledOnWrite"
                BEFORE INSERT OR UPDATE ON "Users"
                FOR EACH ROW EXECUTE FUNCTION "NormalizeUsersProactiveAstraEnabled"();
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

        /// <summary>
        /// The mirror trigger of <see cref="ExpandAiNames"/>, with the same text, because a rollback puts back the schema of that release.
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
