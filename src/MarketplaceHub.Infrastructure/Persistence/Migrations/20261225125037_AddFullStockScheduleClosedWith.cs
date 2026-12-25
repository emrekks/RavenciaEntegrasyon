using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddFullStockScheduleClosedWith : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ClosedCycleMode",
                schema: "integration",
                table: "full_stock_reconcile_schedules",
                type: "character varying(8)",
                maxLength: 8,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ClosedFrequency",
                schema: "integration",
                table: "full_stock_reconcile_schedules",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ClosedCycleMode",
                schema: "integration",
                table: "full_stock_reconcile_schedules");

            migrationBuilder.DropColumn(
                name: "ClosedFrequency",
                schema: "integration",
                table: "full_stock_reconcile_schedules");
        }
    }
}
