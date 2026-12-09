using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class MarketplaceComparisonListShifts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // How often a read saw its list move under it (MarketplaceComparisonRun.ListShifts). A constant default: no table
            // rewrite, earlier runs read 0.
            migrationBuilder.AddColumn<int>(
                name: "ListShifts",
                schema: "catalog",
                table: "marketplace_comparison_runs",
                type: "integer",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ListShifts",
                schema: "catalog",
                table: "marketplace_comparison_runs");
        }
    }
}
