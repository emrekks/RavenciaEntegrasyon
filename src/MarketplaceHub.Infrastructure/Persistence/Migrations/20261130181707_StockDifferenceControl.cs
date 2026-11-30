using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class StockDifferenceControl : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "PreviousObservedAt",
                schema: "inventory",
                table: "channel_inventory_observations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "PreviousQuantity",
                schema: "inventory",
                table: "channel_inventory_observations",
                type: "numeric(19,4)",
                precision: 19,
                scale: 4,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "channel_stock_comparisons",
                schema: "inventory",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ConnectionId = table.Column<Guid>(type: "uuid", nullable: false),
                    VariantId = table.Column<Guid>(type: "uuid", nullable: false),
                    State = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Direction = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    Reason = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    MarketplaceQuantity = table.Column<decimal>(type: "numeric(19,4)", precision: 19, scale: 4, nullable: true),
                    PanelQuantity = table.Column<decimal>(type: "numeric(19,4)", precision: 19, scale: 4, nullable: true),
                    Difference = table.Column<decimal>(type: "numeric(19,4)", precision: 19, scale: 4, nullable: true),
                    ObservedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ComparedObservedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ComparedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ReadNote = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    DifferentSince = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ConsecutiveDifferentReads = table.Column<int>(type: "integer", nullable: false),
                    ExternalCode = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    SaleState = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    Version = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_channel_stock_comparisons", x => x.Id);
                    table.ForeignKey(
                        name: "FK_channel_stock_comparisons_product_variants_TenantId_Variant~",
                        columns: x => new { x.TenantId, x.VariantId },
                        principalSchema: "catalog",
                        principalTable: "product_variants",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "channel_unmatched_listings",
                schema: "inventory",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ConnectionId = table.Column<Guid>(type: "uuid", nullable: false),
                    ExternalCode = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    Barcode = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: true),
                    Sku = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: true),
                    Title = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    Quantity = table.Column<decimal>(type: "numeric(19,4)", precision: 19, scale: 4, nullable: true),
                    Reason = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ObservedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_channel_unmatched_listings", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_channel_stock_comparisons_TenantId_ConnectionId_VariantId",
                schema: "inventory",
                table: "channel_stock_comparisons",
                columns: new[] { "TenantId", "ConnectionId", "VariantId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_channel_stock_comparisons_TenantId_State_Direction_Connecti~",
                schema: "inventory",
                table: "channel_stock_comparisons",
                columns: new[] { "TenantId", "State", "Direction", "ConnectionId" });

            migrationBuilder.CreateIndex(
                name: "IX_channel_stock_comparisons_TenantId_VariantId",
                schema: "inventory",
                table: "channel_stock_comparisons",
                columns: new[] { "TenantId", "VariantId" });

            migrationBuilder.CreateIndex(
                name: "IX_channel_unmatched_listings_TenantId_ConnectionId_ExternalCo~",
                schema: "inventory",
                table: "channel_unmatched_listings",
                columns: new[] { "TenantId", "ConnectionId", "ExternalCode" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "channel_stock_comparisons",
                schema: "inventory");

            migrationBuilder.DropTable(
                name: "channel_unmatched_listings",
                schema: "inventory");

            migrationBuilder.DropColumn(
                name: "PreviousObservedAt",
                schema: "inventory",
                table: "channel_inventory_observations");

            migrationBuilder.DropColumn(
                name: "PreviousQuantity",
                schema: "inventory",
                table: "channel_inventory_observations");
        }
    }
}
