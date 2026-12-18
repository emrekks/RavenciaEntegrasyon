using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    // ARC-016 step 3 (audit 6 Dec 2026): drops ops.feature_flags, the last table of the early design (the server-wide
    // switches are the FeatureFlags configuration section, not this table). Step 1 (f01d45f5c) is live: no code reads or
    // writes it, the reset inventory leaves it alone and no backup, restore or role script names it; the running API and
    // Worker still map it but never query it, so this runs while they serve. On live it held one stale row
    // (external-writes = false, 2 Aug 2026, read-only check 19 Dec 2026); the owner approved dropping it with that row
    // (19 Dec 2026). No view, rule or trigger depends on it; the only grant is ravencia_ro's SELECT.
    // Down() recreates the table EMPTY with the schema it had; the row does not come back. Older nightly backup sets
    // (pg_dump of the whole database) still hold it (docs/RUNBOOK-GERI-ALMA.md section 13).
    /// <inheritdoc />
    public partial class DropUnusedFeatureFlagsTable : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // expand-contract: phase 2 of f01d45f5c (ARC-016 step 1, "Stop touching the unused reconciliation and feature flag tables")
            migrationBuilder.DropTable(
                name: "feature_flags",
                schema: "ops");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "feature_flags",
                schema: "ops",
                columns: table => new
                {
                    Key = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_feature_flags", x => x.Key);
                });
        }
    }
}
