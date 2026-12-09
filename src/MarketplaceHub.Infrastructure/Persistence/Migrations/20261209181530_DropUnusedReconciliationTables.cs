using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    // ARC-016 step 2 (audit 6 Dec 2026): drops integration.reconciliation_differences and integration.reconciliation_runs.
    // Both were never written: 0 rows each on live (read-only check 9 Dec 2026, pg_stat n_tup_ins/upd/del 0), no view,
    // trigger or function names them, and the only foreign keys are their own (differences -> runs, runs ->
    // platform_connections). Step 1 (f01d45f5c, ARC-016 step 1) is live: the running API and Worker map neither table and
    // no code, reset inventory, backup, restore or role script touches them, so this runs while they serve.
    // Down() recreates both tables EMPTY with the schema they had; it cannot bring back data (there was none). Older
    // nightly backup sets (pg_dump of the whole database) still hold the empty tables (docs/RUNBOOK-GERI-ALMA.md section 13).
    // ops.feature_flags is not dropped here: its one stale row keeps it out of this migration.
    /// <inheritdoc />
    public partial class DropUnusedReconciliationTables : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // expand-contract: phase 2 of f01d45f5c (ARC-016 step 1, "Stop touching the unused reconciliation and feature flag tables")
            migrationBuilder.DropTable(
                name: "reconciliation_differences",
                schema: "integration");

            migrationBuilder.DropTable(
                name: "reconciliation_runs",
                schema: "integration");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "reconciliation_runs",
                schema: "integration",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ComparedCount = table.Column<int>(type: "integer", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ConnectionId = table.Column<Guid>(type: "uuid", nullable: false),
                    DifferenceCount = table.Column<int>(type: "integer", nullable: false),
                    Scope = table.Column<string>(type: "character varying(96)", maxLength: 96, nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Status = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_reconciliation_runs", x => x.Id);
                    table.UniqueConstraint("AK_reconciliation_runs_TenantId_Id", x => new { x.TenantId, x.Id });
                    table.ForeignKey(
                        name: "FK_reconciliation_runs_platform_connections_TenantId_Connectio~",
                        columns: x => new { x.TenantId, x.ConnectionId },
                        principalSchema: "integration",
                        principalTable: "platform_connections",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "reconciliation_differences",
                schema: "integration",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    EntityKey = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    EntityType = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    FieldName = table.Column<string>(type: "character varying(96)", maxLength: 96, nullable: false),
                    LocalValueHash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    RemoteValueHash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    Resolution = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_reconciliation_differences", x => x.Id);
                    table.ForeignKey(
                        name: "FK_reconciliation_differences_reconciliation_runs_TenantId_Run~",
                        columns: x => new { x.TenantId, x.RunId },
                        principalSchema: "integration",
                        principalTable: "reconciliation_runs",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_reconciliation_differences_TenantId_RunId_EntityType_Entity~",
                schema: "integration",
                table: "reconciliation_differences",
                columns: new[] { "TenantId", "RunId", "EntityType", "EntityKey", "FieldName" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_reconciliation_runs_TenantId_ConnectionId_StartedAt",
                schema: "integration",
                table: "reconciliation_runs",
                columns: new[] { "TenantId", "ConnectionId", "StartedAt" });
        }
    }
}
