using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Orbit.Infrastructure.Migrations
{
    /// <summary>
    /// Keeps the hash of the token that the current one replaced, so a renewal whose answer got lost keeps its session.
    /// </summary>
    public partial class AddSessionPreviousTokenHash : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                SET LOCAL lock_timeout = '5s';
                ALTER TABLE "UserSessions" ADD COLUMN IF NOT EXISTS "PreviousTokenHash" character varying(128);
                """);

            migrationBuilder.Sql("""
                CREATE INDEX CONCURRENTLY IF NOT EXISTS "IX_UserSessions_PreviousTokenHash"
                ON "UserSessions" ("PreviousTokenHash");
                """, suppressTransaction: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_UserSessions_PreviousTokenHash",
                table: "UserSessions");

            migrationBuilder.DropColumn(
                name: "PreviousTokenHash",
                table: "UserSessions");
        }
    }
}
