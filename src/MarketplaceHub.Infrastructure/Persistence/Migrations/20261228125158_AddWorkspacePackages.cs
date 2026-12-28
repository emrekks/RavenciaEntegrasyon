using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddWorkspacePackages : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "PackageId",
                schema: "iam",
                table: "tenants",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "packages",
                schema: "iam",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    Position = table.Column<int>(type: "integer", nullable: false),
                    Stores = table.Column<int>(type: "integer", nullable: false),
                    Products = table.Column<int>(type: "integer", nullable: false),
                    Users = table.Column<int>(type: "integer", nullable: false),
                    StorageGb = table.Column<int>(type: "integer", nullable: false),
                    Jobs = table.Column<int>(type: "integer", nullable: false),
                    CatalogRequests = table.Column<int>(type: "integer", nullable: false),
                    PanelRequests = table.Column<int>(type: "integer", nullable: false),
                    QuerySeconds = table.Column<int>(type: "integer", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_packages", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "tenant_quotas",
                schema: "iam",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Stores = table.Column<int>(type: "integer", nullable: true),
                    Products = table.Column<int>(type: "integer", nullable: true),
                    Users = table.Column<int>(type: "integer", nullable: true),
                    StorageGb = table.Column<int>(type: "integer", nullable: true),
                    Jobs = table.Column<int>(type: "integer", nullable: true),
                    CatalogRequests = table.Column<int>(type: "integer", nullable: true),
                    PanelRequests = table.Column<int>(type: "integer", nullable: true),
                    QuerySeconds = table.Column<int>(type: "integer", nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_tenant_quotas", x => x.TenantId);
                    table.ForeignKey(
                        name: "FK_tenant_quotas_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "iam",
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            // migration-lock-ok: iam.tenants holds 1 row on live (27 Dec 2026, read-only check; opening another workspace is switched off); the
            // plain index and the validated foreign key take milliseconds.
            migrationBuilder.CreateIndex(
                name: "IX_tenants_PackageId",
                schema: "iam",
                table: "tenants",
                column: "PackageId");

            migrationBuilder.CreateIndex(
                name: "IX_packages_Name",
                schema: "iam",
                table: "packages",
                column: "Name",
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_tenants_packages_PackageId",
                schema: "iam",
                table: "tenants",
                column: "PackageId",
                principalSchema: "iam",
                principalTable: "packages",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            // The three the installation starts with (tenant plan 5.1); their names and numbers change in Admin Paneli from then on.
            migrationBuilder.Sql("""
                INSERT INTO iam.packages ("Id", "Name", "Position", "Stores", "Products", "Users", "StorageGb", "Jobs", "CatalogRequests", "PanelRequests", "QuerySeconds", "UpdatedAt", "Version")
                VALUES
                    ('019b6500-0000-7000-8000-000000000001', 'Küçük', 1, 2, 1000, 2, 5, 2, 15, 8, 30, now(), 1),
                    ('019b6500-0000-7000-8000-000000000002', 'Orta', 2, 4, 5000, 3, 10, 3, 25, 12, 30, now(), 1),
                    ('019b6500-0000-7000-8000-000000000003', 'Büyük', 3, 8, 20000, 6, 25, 5, 40, 16, 30, now(), 1);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_tenants_packages_PackageId",
                schema: "iam",
                table: "tenants");

            migrationBuilder.DropTable(
                name: "packages",
                schema: "iam");

            migrationBuilder.DropTable(
                name: "tenant_quotas",
                schema: "iam");

            migrationBuilder.DropIndex(
                name: "IX_tenants_PackageId",
                schema: "iam",
                table: "tenants");

            migrationBuilder.DropColumn(
                name: "PackageId",
                schema: "iam",
                table: "tenants");
        }
    }
}
