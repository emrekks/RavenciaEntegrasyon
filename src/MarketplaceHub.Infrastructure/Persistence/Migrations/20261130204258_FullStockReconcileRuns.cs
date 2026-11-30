using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class FullStockReconcileRuns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "full_stock_reconcile_runs",
                schema: "integration",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ConnectionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Trigger = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    RequestedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    RequestKey = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    PlannedJson = table.Column<string>(type: "text", nullable: false),
                    PlannedCount = table.Column<int>(type: "integer", nullable: false),
                    UnitCount = table.Column<int>(type: "integer", nullable: false),
                    ZeroCount = table.Column<int>(type: "integer", nullable: false),
                    NeverSentCount = table.Column<int>(type: "integer", nullable: false),
                    Cursor = table.Column<int>(type: "integer", nullable: false),
                    ProcessedCount = table.Column<int>(type: "integer", nullable: false),
                    SentCount = table.Column<int>(type: "integer", nullable: false),
                    AppliedCount = table.Column<int>(type: "integer", nullable: false),
                    RejectedCount = table.Column<int>(type: "integer", nullable: false),
                    UnknownCount = table.Column<int>(type: "integer", nullable: false),
                    SkippedCount = table.Column<int>(type: "integer", nullable: false),
                    BatchSize = table.Column<int>(type: "integer", nullable: false),
                    CurrentJobId = table.Column<Guid>(type: "uuid", nullable: true),
                    CurrentJobLines = table.Column<int>(type: "integer", nullable: false),
                    PauseReason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Version = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_full_stock_reconcile_runs", x => x.Id);
                    table.ForeignKey(
                        name: "FK_full_stock_reconcile_runs_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "iam",
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "full_stock_reconcile_schedules",
                schema: "integration",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ConnectionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Frequency = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    Hour = table.Column<int>(type: "integer", nullable: false),
                    DayOfWeek = table.Column<int>(type: "integer", nullable: false),
                    LastStartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_full_stock_reconcile_schedules", x => x.Id);
                    table.CheckConstraint("ck_full_stock_reconcile_schedule", "\"Hour\" BETWEEN 0 AND 23 AND \"DayOfWeek\" BETWEEN 0 AND 6 AND \"Frequency\" IN ('OFF', 'DAILY', 'WEEKLY')");
                    table.ForeignKey(
                        name: "FK_full_stock_reconcile_schedules_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "iam",
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_full_stock_reconcile_runs_TenantId_ConnectionId_CreatedAt",
                schema: "integration",
                table: "full_stock_reconcile_runs",
                columns: new[] { "TenantId", "ConnectionId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_full_stock_reconcile_runs_TenantId_RequestKey",
                schema: "integration",
                table: "full_stock_reconcile_runs",
                columns: new[] { "TenantId", "RequestKey" });

            migrationBuilder.CreateIndex(
                name: "ux_full_stock_reconcile_runs_open",
                schema: "integration",
                table: "full_stock_reconcile_runs",
                columns: new[] { "TenantId", "ConnectionId" },
                unique: true,
                filter: "\"Status\" IN ('RUNNING', 'PAUSED')");

            migrationBuilder.CreateIndex(
                name: "IX_full_stock_reconcile_schedules_TenantId_ConnectionId",
                schema: "integration",
                table: "full_stock_reconcile_schedules",
                columns: new[] { "TenantId", "ConnectionId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "full_stock_reconcile_runs",
                schema: "integration");

            migrationBuilder.DropTable(
                name: "full_stock_reconcile_schedules",
                schema: "integration");
        }
    }
}
