using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddBackgroundRuns : Migration
    {
        // Background runs (17 Dec 2026, bulk return decision in the background): two NEW, empty tables and their keys only. No
        // existing table, column, index or row is changed and no row is written. The foreign keys to iam.tenants take a short
        // SHARE ROW EXCLUSIVE lock on that table while the new tables are created (no scan: they are empty). The items have no
        // key to the jobs (the job retention removes jobs on its own); they name their run with its tenant (TenantId, RunId). Down drops
        // both tables (the items first).
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "background_runs",
                schema: "ops",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    Title = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Total = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ResultJson = table.Column<string>(type: "text", nullable: true),
                    Version = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_background_runs", x => x.Id);
                    table.UniqueConstraint("AK_background_runs_TenantId_Id", x => new { x.TenantId, x.Id });
                    table.CheckConstraint("ck_background_runs_status", "\"Status\" IN ('RUNNING','COMPLETED')");
                    table.ForeignKey(
                        name: "FK_background_runs_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "iam",
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "background_run_items",
                schema: "ops",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    SubjectType = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    SubjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    Label = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    PlatformCode = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    CommandJson = table.Column<string>(type: "text", nullable: false),
                    SnapshotJson = table.Column<string>(type: "text", nullable: false),
                    Attempt = table.Column<int>(type: "integer", nullable: false),
                    JobId = table.Column<Guid>(type: "uuid", nullable: true),
                    Status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    ErrorCode = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    Message = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    StockAdded = table.Column<decimal>(type: "numeric(18,3)", precision: 18, scale: 3, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CheckedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Version = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_background_run_items", x => x.Id);
                    table.CheckConstraint("ck_background_run_items_status", "\"Status\" IN ('QUEUED','RUNNING','SUCCEEDED','FAILED','UNKNOWN')");
                    table.ForeignKey(
                        name: "FK_background_run_items_background_runs_TenantId_RunId",
                        columns: x => new { x.TenantId, x.RunId },
                        principalSchema: "ops",
                        principalTable: "background_runs",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_background_run_items_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "iam",
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_background_run_items_TenantId_RunId_SubjectId",
                schema: "ops",
                table: "background_run_items",
                columns: new[] { "TenantId", "RunId", "SubjectId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_background_run_items_TenantId_Status",
                schema: "ops",
                table: "background_run_items",
                columns: new[] { "TenantId", "Status" });

            migrationBuilder.CreateIndex(
                name: "ux_background_run_items_open_subject",
                schema: "ops",
                table: "background_run_items",
                columns: new[] { "TenantId", "SubjectType", "SubjectId" },
                unique: true,
                filter: "\"Status\" IN ('QUEUED','RUNNING')");

            migrationBuilder.CreateIndex(
                name: "IX_background_runs_TenantId_Status_CreatedAt",
                schema: "ops",
                table: "background_runs",
                columns: new[] { "TenantId", "Status", "CreatedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "background_run_items",
                schema: "ops");

            migrationBuilder.DropTable(
                name: "background_runs",
                schema: "ops");
        }
    }
}
