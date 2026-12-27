using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Orbit.Infrastructure.Migrations
{
    /// <summary>
    /// Takes each open task with no date out of a dated habit, where no list shows it. The API refuses the pair since orbit-api#423.
    /// https://www.postgresql.org/docs/17/explicit-locking.html: each id range commits alone, so a row lock lasts for one range only.
    /// </summary>
    public partial class FreeDatelessTasksFromDatedHabits : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            for (var range = 0; range < 16; range++)
            {
                var after = $"{range:x}0000000-0000-0000-0000-000000000000";
                var upTo = range == 15 ? "ffffffff-ffff-ffff-ffff-ffffffffffff" : $"{range + 1:x}0000000-0000-0000-0000-000000000000";
                migrationBuilder.Sql($"""
                    UPDATE "Habits" AS task SET "ParentHabitId" = NULL, "UpdatedAtUtc" = now()
                    WHERE task."Schedule" = 3 AND NOT task."IsDeleted" AND NOT task."IsCompleted"
                    AND EXISTS (SELECT 1 FROM "Habits" AS parent
                        WHERE parent."Id" = task."ParentHabitId" AND parent."Schedule" <> 3 AND NOT parent."IsDeleted")
                    AND "Id" > '{after}' AND "Id" <= '{upTo}';
                    """, suppressTransaction: true);
            }
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
