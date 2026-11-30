using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class MarketplaceComparisonGroups : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "PassiveOffer",
                schema: "catalog",
                table: "marketplace_comparison_runs",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "SecondListing",
                schema: "catalog",
                table: "marketplace_comparison_runs",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "Brand",
                schema: "catalog",
                table: "marketplace_comparison_rows",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Colour",
                schema: "catalog",
                table: "marketplace_comparison_rows",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ModelId",
                schema: "catalog",
                table: "marketplace_comparison_rows",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "PrimaryRank",
                schema: "catalog",
                table: "marketplace_comparison_rows",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Size",
                schema: "catalog",
                table: "marketplace_comparison_rows",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PassiveOffer",
                schema: "catalog",
                table: "marketplace_comparison_runs");

            migrationBuilder.DropColumn(
                name: "SecondListing",
                schema: "catalog",
                table: "marketplace_comparison_runs");

            migrationBuilder.DropColumn(
                name: "Brand",
                schema: "catalog",
                table: "marketplace_comparison_rows");

            migrationBuilder.DropColumn(
                name: "Colour",
                schema: "catalog",
                table: "marketplace_comparison_rows");

            migrationBuilder.DropColumn(
                name: "ModelId",
                schema: "catalog",
                table: "marketplace_comparison_rows");

            migrationBuilder.DropColumn(
                name: "PrimaryRank",
                schema: "catalog",
                table: "marketplace_comparison_rows");

            migrationBuilder.DropColumn(
                name: "Size",
                schema: "catalog",
                table: "marketplace_comparison_rows");
        }
    }
}
