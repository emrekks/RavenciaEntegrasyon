using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPackageReadPaces : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "FullStockFrequency",
                schema: "iam",
                table: "packages",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "DAILY");

            // The pace the three packages start with (tenant plan 5.4); it changes in Admin Paneli from then on. The first one stays daily.
            migrationBuilder.Sql("""
                UPDATE iam.packages SET "FullStockFrequency" = 'EVERY_4_HOURS' WHERE "Id" = '019b6500-0000-7000-8000-000000000002';
                UPDATE iam.packages SET "FullStockFrequency" = 'EVERY_2_HOURS' WHERE "Id" = '019b6500-0000-7000-8000-000000000003';
                """);

            migrationBuilder.CreateTable(
                name: "package_cadences",
                schema: "iam",
                columns: table => new
                {
                    PackageId = table.Column<Guid>(type: "uuid", nullable: false),
                    PlatformCode = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ResourceType = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    IntervalSeconds = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_package_cadences", x => new { x.PackageId, x.PlatformCode, x.ResourceType });
                    table.ForeignKey(
                        name: "FK_package_cadences_packages_PackageId",
                        column: x => x.PackageId,
                        principalSchema: "iam",
                        principalTable: "packages",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "package_cadences",
                schema: "iam");

            migrationBuilder.DropColumn(
                name: "FullStockFrequency",
                schema: "iam",
                table: "packages");
        }
    }
}
