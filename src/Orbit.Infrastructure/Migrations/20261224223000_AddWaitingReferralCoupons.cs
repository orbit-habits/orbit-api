using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Orbit.Infrastructure.Migrations
{
    /// <summary>
    /// Adds the unused referral coupons that wait behind the current one. The column is nullable with no default and no backfill,
    /// so the previous release keeps reading and writing the table.
    /// </summary>
    public partial class AddWaitingReferralCoupons : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("SET LOCAL lock_timeout = '5s';");
            migrationBuilder.AddColumn<string>(
                name: "WaitingReferralCouponIds",
                table: "Users",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("SET LOCAL lock_timeout = '5s';");
            migrationBuilder.DropColumn(
                name: "WaitingReferralCouponIds",
                table: "Users");
        }
    }
}
