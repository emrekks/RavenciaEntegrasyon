using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class MarketplaceComparisonFields : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ScopeModelIds",
                schema: "catalog",
                table: "marketplace_comparison_runs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Cells",
                schema: "catalog",
                table: "marketplace_comparison_rows",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DifferingFields",
                schema: "catalog",
                table: "marketplace_comparison_rows",
                type: "character varying(512)",
                maxLength: 512,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ScopeModelIds",
                schema: "catalog",
                table: "marketplace_comparison_runs");

            migrationBuilder.DropColumn(
                name: "Cells",
                schema: "catalog",
                table: "marketplace_comparison_rows");

            migrationBuilder.DropColumn(
                name: "DifferingFields",
                schema: "catalog",
                table: "marketplace_comparison_rows");
        }
    }
}
