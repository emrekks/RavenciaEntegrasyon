using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    // ARC-001 exit, step 2: drops integration.offer_write_shadow_diffs, the offer write model's measurement against the old send
    // rule (F0-F4). Step 1 (6ccf0dcfe, "Remove the offer write model's measurement and mirror scan") must be live first: from that
    // release on no code reads or writes the table (its folds, the mirror, the seeding pass, the 14-day retention step, the resets
    // and the connection purge all stopped; UnusedTablesTests held it), so this runs while that release's API and Worker serve.
    // Shipped in the same release as step 1 it would drop the table under the previous Worker, whose model folds still insert
    // into it in their own transactions. No foreign key, view, rule or trigger depends on the table; its rows are measurement
    // only (read and explained by the analysis of 20 Dec 2026, which is kept outside the database).
    // Down() recreates the table EMPTY with the schema it had (columns, primary key, both indexes); the rows do not come back.
    // Older nightly backup sets (pg_dump of the whole database) still hold them (docs/RUNBOOK-GERI-ALMA.md section 13).
    /// <inheritdoc />
    public partial class DropOfferWriteShadowDiffs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // expand-contract: phase 2 of 6ccf0dcfe (ARC-001 exit, step 1: nothing reads or writes integration.offer_write_shadow_diffs)
            // IF EXISTS: idempotent, so a database where the table is already gone migrates as well. No data is copied.
            migrationBuilder.Sql("DROP TABLE IF EXISTS integration.offer_write_shadow_diffs;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "offer_write_shadow_diffs",
                schema: "integration",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ConnectionId = table.Column<Guid>(type: "uuid", nullable: false),
                    OfferId = table.Column<Guid>(type: "uuid", nullable: false),
                    JobId = table.Column<Guid>(type: "uuid", nullable: true),
                    Kind = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    Fingerprint = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Detail = table.Column<string>(type: "jsonb", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_offer_write_shadow_diffs", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_offer_write_shadow_diffs_TenantId_CreatedAt",
                schema: "integration",
                table: "offer_write_shadow_diffs",
                columns: new[] { "TenantId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_offer_write_shadow_diffs_TenantId_OfferId_Kind_Fingerprint",
                schema: "integration",
                table: "offer_write_shadow_diffs",
                columns: new[] { "TenantId", "OfferId", "Kind", "Fingerprint" },
                unique: true);
        }
    }
}
