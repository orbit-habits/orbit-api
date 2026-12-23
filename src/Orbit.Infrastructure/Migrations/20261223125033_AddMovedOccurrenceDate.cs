using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Orbit.Infrastructure.Migrations
{
    /// <summary>
    /// Adds the one moved occurrence of a recurring habit and its value before a skip, for the undo. Both columns are nullable
    /// with no backfill, so the previous release keeps reading and writing the table.
    /// </summary>
    public partial class AddMovedOccurrenceDate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("SET LOCAL lock_timeout = '5s';");
            migrationBuilder.AddColumn<DateOnly>(
                name: "PreviousMovedOccurrenceDate",
                table: "HabitSkipUndos",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "MovedOccurrenceDate",
                table: "Habits",
                type: "date",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("SET LOCAL lock_timeout = '5s';");
            migrationBuilder.DropColumn(
                name: "PreviousMovedOccurrenceDate",
                table: "HabitSkipUndos");

            migrationBuilder.DropColumn(
                name: "MovedOccurrenceDate",
                table: "Habits");
        }
    }
}
