using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class MarketplaceComparisonRuns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "marketplace_comparison_runs",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ConnectionId = table.Column<Guid>(type: "uuid", nullable: false),
                    BatchId = table.Column<Guid>(type: "uuid", nullable: false),
                    RequestedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    Scope = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Fields = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    JobId = table.Column<Guid>(type: "uuid", nullable: true),
                    NextCursor = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                    PagesRead = table.Column<int>(type: "integer", nullable: false),
                    TotalListings = table.Column<int>(type: "integer", nullable: true),
                    ListingsRead = table.Column<int>(type: "integer", nullable: false),
                    Same = table.Column<int>(type: "integer", nullable: false),
                    Different = table.Column<int>(type: "integer", nullable: false),
                    Unmatched = table.Column<int>(type: "integer", nullable: false),
                    Missing = table.Column<int>(type: "integer", nullable: true),
                    Skipped = table.Column<int>(type: "integer", nullable: false),
                    Unreadable = table.Column<int>(type: "integer", nullable: false),
                    Error = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    CancelRequested = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Version = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_marketplace_comparison_runs", x => x.Id);
                    table.UniqueConstraint("AK_marketplace_comparison_runs_TenantId_Id", x => new { x.TenantId, x.Id });
                });

            migrationBuilder.CreateTable(
                name: "marketplace_comparison_rows",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    Outcome = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Field = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    Direction = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    VariantId = table.Column<Guid>(type: "uuid", nullable: true),
                    ProductId = table.Column<Guid>(type: "uuid", nullable: true),
                    ModelCode = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    Sku = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    Barcode = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    Title = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    PanelValue = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    MarketplaceValue = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    Difference = table.Column<decimal>(type: "numeric(19,4)", precision: 19, scale: 4, nullable: true),
                    Note = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    ExternalCode = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    RelatedVariantIds = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_marketplace_comparison_rows", x => x.Id);
                    table.ForeignKey(
                        name: "FK_marketplace_comparison_rows_marketplace_comparison_runs_Ten~",
                        columns: x => new { x.TenantId, x.RunId },
                        principalSchema: "catalog",
                        principalTable: "marketplace_comparison_runs",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_marketplace_comparison_rows_TenantId_RunId_Outcome_Field",
                schema: "catalog",
                table: "marketplace_comparison_rows",
                columns: new[] { "TenantId", "RunId", "Outcome", "Field" });

            migrationBuilder.CreateIndex(
                name: "IX_marketplace_comparison_runs_TenantId_ConnectionId_CreatedAt",
                schema: "catalog",
                table: "marketplace_comparison_runs",
                columns: new[] { "TenantId", "ConnectionId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "ux_marketplace_comparison_runs_open",
                schema: "catalog",
                table: "marketplace_comparison_runs",
                columns: new[] { "TenantId", "ConnectionId" },
                unique: true,
                filter: "\"Status\" IN ('PENDING', 'RUNNING')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "marketplace_comparison_rows",
                schema: "catalog");

            migrationBuilder.DropTable(
                name: "marketplace_comparison_runs",
                schema: "catalog");
        }
    }
}
