using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Orbit.Infrastructure.Migrations
{
    /// <summary>
    /// Keeps the days of the plan of a habit that a skip or a move set aside, and the days that each skip receipt gives back on undo.
    /// </summary>
    public partial class AddHabitSetAsideDates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                SET LOCAL lock_timeout = '5s';
                ALTER TABLE "Habits" ADD COLUMN IF NOT EXISTS "SetAsideDates" jsonb NOT NULL DEFAULT '[]'::jsonb;
                ALTER TABLE "HabitSkipUndos" ADD COLUMN IF NOT EXISTS "SetAsideDates" jsonb NOT NULL DEFAULT '[]'::jsonb;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "SetAsideDates",
                table: "HabitSkipUndos");

            migrationBuilder.DropColumn(
                name: "SetAsideDates",
                table: "Habits");
        }
    }
}
