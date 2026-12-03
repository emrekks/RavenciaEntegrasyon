using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    // Nightly "read, compare, send the differences, prove" (plan of 2 Dec 2026, §5), phase A1: additive only, nothing reads
    // these yet. Runs and schedules get Mode (default FULL: every existing row reads FULL, as every run works today), the
    // runs their phase, comparison ids, proof timing and counts (all nullable, VerifyAttempts default 0); comparison runs
    // their Purpose (null: the owner's own) and the nightly run they belong to; a new, empty full_stock_reconcile_lines
    // table. Columns with a constant default or none are metadata-only in PostgreSQL (no table rewrite, a short lock). Down
    // drops exactly these.
    /// <inheritdoc />
    public partial class NightlyReconcileDiffColumns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Purpose",
                schema: "catalog",
                table: "marketplace_comparison_runs",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ReconcileRunId",
                schema: "catalog",
                table: "marketplace_comparison_runs",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Mode",
                schema: "integration",
                table: "full_stock_reconcile_schedules",
                type: "character varying(8)",
                maxLength: 8,
                nullable: false,
                defaultValue: "FULL");

            migrationBuilder.AddColumn<int>(
                name: "ClosedCount",
                schema: "integration",
                table: "full_stock_reconcile_runs",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "DiffCount",
                schema: "integration",
                table: "full_stock_reconcile_runs",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "DiffPriceCount",
                schema: "integration",
                table: "full_stock_reconcile_runs",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "DiffStockCount",
                schema: "integration",
                table: "full_stock_reconcile_runs",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FallbackReason",
                schema: "integration",
                table: "full_stock_reconcile_runs",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "HeldPriceDiffCount",
                schema: "integration",
                table: "full_stock_reconcile_runs",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ListingsRead",
                schema: "integration",
                table: "full_stock_reconcile_runs",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Mode",
                schema: "integration",
                table: "full_stock_reconcile_runs",
                type: "character varying(8)",
                maxLength: 8,
                nullable: false,
                defaultValue: "FULL");

            migrationBuilder.AddColumn<int>(
                name: "NotProvenCount",
                schema: "integration",
                table: "full_stock_reconcile_runs",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "OpenDiffCount",
                schema: "integration",
                table: "full_stock_reconcile_runs",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "OutcomeJson",
                schema: "integration",
                table: "full_stock_reconcile_runs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Phase",
                schema: "integration",
                table: "full_stock_reconcile_runs",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "PhaseChangedAt",
                schema: "integration",
                table: "full_stock_reconcile_runs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ReadComparisonRunId",
                schema: "integration",
                table: "full_stock_reconcile_runs",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SameCount",
                schema: "integration",
                table: "full_stock_reconcile_runs",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "UnreadableNotSendableCount",
                schema: "integration",
                table: "full_stock_reconcile_runs",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "UnreadableSentCount",
                schema: "integration",
                table: "full_stock_reconcile_runs",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "VerifyAttempts",
                schema: "integration",
                table: "full_stock_reconcile_runs",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<Guid>(
                name: "VerifyComparisonRunId",
                schema: "integration",
                table: "full_stock_reconcile_runs",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "VerifyDueAt",
                schema: "integration",
                table: "full_stock_reconcile_runs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "WouldSendCount",
                schema: "integration",
                table: "full_stock_reconcile_runs",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "full_stock_reconcile_lines",
                schema: "integration",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    ConnectionId = table.Column<Guid>(type: "uuid", nullable: false),
                    VariantId = table.Column<Guid>(type: "uuid", nullable: false),
                    OfferId = table.Column<Guid>(type: "uuid", nullable: true),
                    Unit = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    DiffFields = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    ReadOutcome = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    PanelStockAtRead = table.Column<decimal>(type: "numeric(19,4)", precision: 19, scale: 4, nullable: true),
                    MarketStockAtRead = table.Column<decimal>(type: "numeric(19,4)", precision: 19, scale: 4, nullable: true),
                    PanelSaleAtRead = table.Column<decimal>(type: "numeric(19,4)", precision: 19, scale: 4, nullable: true),
                    MarketSaleAtRead = table.Column<decimal>(type: "numeric(19,4)", precision: 19, scale: 4, nullable: true),
                    PanelListAtRead = table.Column<decimal>(type: "numeric(19,4)", precision: 19, scale: 4, nullable: true),
                    MarketListAtRead = table.Column<decimal>(type: "numeric(19,4)", precision: 19, scale: 4, nullable: true),
                    ProjectionVersionAtRead = table.Column<long>(type: "bigint", nullable: true),
                    PriceVersionAtRead = table.Column<long>(type: "bigint", nullable: true),
                    SendJobId = table.Column<Guid>(type: "uuid", nullable: true),
                    SendResult = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    SendErrorCode = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    SentQuantity = table.Column<decimal>(type: "numeric(19,4)", precision: 19, scale: 4, nullable: true),
                    SentSalePrice = table.Column<decimal>(type: "numeric(19,4)", precision: 19, scale: 4, nullable: true),
                    SentListPrice = table.Column<decimal>(type: "numeric(19,4)", precision: 19, scale: 4, nullable: true),
                    PriceHeldReason = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    VerifyStock = table.Column<decimal>(type: "numeric(19,4)", precision: 19, scale: 4, nullable: true),
                    VerifySale = table.Column<decimal>(type: "numeric(19,4)", precision: 19, scale: 4, nullable: true),
                    VerifyList = table.Column<decimal>(type: "numeric(19,4)", precision: 19, scale: 4, nullable: true),
                    VerifyAttempt = table.Column<int>(type: "integer", nullable: true),
                    Outcome = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    OutcomeNote = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_full_stock_reconcile_lines", x => x.Id);
                    table.ForeignKey(
                        name: "FK_full_stock_reconcile_lines_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "iam",
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_full_stock_reconcile_lines_RunId_Outcome",
                schema: "integration",
                table: "full_stock_reconcile_lines",
                columns: new[] { "RunId", "Outcome" });

            migrationBuilder.CreateIndex(
                name: "IX_full_stock_reconcile_lines_TenantId_ConnectionId_VariantId_~",
                schema: "integration",
                table: "full_stock_reconcile_lines",
                columns: new[] { "TenantId", "ConnectionId", "VariantId", "CreatedAt" },
                descending: new[] { false, false, false, true });

            // The schedule check goes on NOT VALID (a short lock, no scan while the previous API and Worker run), then is
            // validated, which takes only a SHARE UPDATE EXCLUSIVE lock. Every existing row reads FULL (the column default).
            migrationBuilder.Sql(
                "ALTER TABLE integration.full_stock_reconcile_schedules ADD CONSTRAINT ck_full_stock_reconcile_schedule_mode CHECK (\"Mode\" IN ('FULL', 'SHADOW', 'DIFF')) NOT VALID");
            migrationBuilder.Sql(
                "ALTER TABLE integration.full_stock_reconcile_schedules VALIDATE CONSTRAINT ck_full_stock_reconcile_schedule_mode");

            // The comparison runs' purpose index is built CONCURRENTLY (AddProductVariantModelCodeIndex pattern): it never
            // blocks the running jobs' reads or writes; an INVALID index an interrupted run left is dropped first.
            migrationBuilder.Sql("SET lock_timeout = 0", suppressTransaction: true);
            migrationBuilder.Sql(
                "DROP INDEX CONCURRENTLY IF EXISTS catalog.\"IX_marketplace_comparison_runs_TenantId_ConnectionId_Purpose\"",
                suppressTransaction: true);
            migrationBuilder.Sql(
                "CREATE INDEX CONCURRENTLY \"IX_marketplace_comparison_runs_TenantId_ConnectionId_Purpose\" ON catalog.marketplace_comparison_runs (\"TenantId\", \"ConnectionId\", \"Purpose\")",
                suppressTransaction: true);
            migrationBuilder.Sql("RESET lock_timeout", suppressTransaction: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "full_stock_reconcile_lines",
                schema: "integration");

            migrationBuilder.DropIndex(
                name: "IX_marketplace_comparison_runs_TenantId_ConnectionId_Purpose",
                schema: "catalog",
                table: "marketplace_comparison_runs");

            migrationBuilder.DropCheckConstraint(
                name: "ck_full_stock_reconcile_schedule_mode",
                schema: "integration",
                table: "full_stock_reconcile_schedules");

            migrationBuilder.DropColumn(
                name: "Purpose",
                schema: "catalog",
                table: "marketplace_comparison_runs");

            migrationBuilder.DropColumn(
                name: "ReconcileRunId",
                schema: "catalog",
                table: "marketplace_comparison_runs");

            migrationBuilder.DropColumn(
                name: "Mode",
                schema: "integration",
                table: "full_stock_reconcile_schedules");

            migrationBuilder.DropColumn(
                name: "ClosedCount",
                schema: "integration",
                table: "full_stock_reconcile_runs");

            migrationBuilder.DropColumn(
                name: "DiffCount",
                schema: "integration",
                table: "full_stock_reconcile_runs");

            migrationBuilder.DropColumn(
                name: "DiffPriceCount",
                schema: "integration",
                table: "full_stock_reconcile_runs");

            migrationBuilder.DropColumn(
                name: "DiffStockCount",
                schema: "integration",
                table: "full_stock_reconcile_runs");

            migrationBuilder.DropColumn(
                name: "FallbackReason",
                schema: "integration",
                table: "full_stock_reconcile_runs");

            migrationBuilder.DropColumn(
                name: "HeldPriceDiffCount",
                schema: "integration",
                table: "full_stock_reconcile_runs");

            migrationBuilder.DropColumn(
                name: "ListingsRead",
                schema: "integration",
                table: "full_stock_reconcile_runs");

            migrationBuilder.DropColumn(
                name: "Mode",
                schema: "integration",
                table: "full_stock_reconcile_runs");

            migrationBuilder.DropColumn(
                name: "NotProvenCount",
                schema: "integration",
                table: "full_stock_reconcile_runs");

            migrationBuilder.DropColumn(
                name: "OpenDiffCount",
                schema: "integration",
                table: "full_stock_reconcile_runs");

            migrationBuilder.DropColumn(
                name: "OutcomeJson",
                schema: "integration",
                table: "full_stock_reconcile_runs");

            migrationBuilder.DropColumn(
                name: "Phase",
                schema: "integration",
                table: "full_stock_reconcile_runs");

            migrationBuilder.DropColumn(
                name: "PhaseChangedAt",
                schema: "integration",
                table: "full_stock_reconcile_runs");

            migrationBuilder.DropColumn(
                name: "ReadComparisonRunId",
                schema: "integration",
                table: "full_stock_reconcile_runs");

            migrationBuilder.DropColumn(
                name: "SameCount",
                schema: "integration",
                table: "full_stock_reconcile_runs");

            migrationBuilder.DropColumn(
                name: "UnreadableNotSendableCount",
                schema: "integration",
                table: "full_stock_reconcile_runs");

            migrationBuilder.DropColumn(
                name: "UnreadableSentCount",
                schema: "integration",
                table: "full_stock_reconcile_runs");

            migrationBuilder.DropColumn(
                name: "VerifyAttempts",
                schema: "integration",
                table: "full_stock_reconcile_runs");

            migrationBuilder.DropColumn(
                name: "VerifyComparisonRunId",
                schema: "integration",
                table: "full_stock_reconcile_runs");

            migrationBuilder.DropColumn(
                name: "VerifyDueAt",
                schema: "integration",
                table: "full_stock_reconcile_runs");

            migrationBuilder.DropColumn(
                name: "WouldSendCount",
                schema: "integration",
                table: "full_stock_reconcile_runs");
        }
    }
}
