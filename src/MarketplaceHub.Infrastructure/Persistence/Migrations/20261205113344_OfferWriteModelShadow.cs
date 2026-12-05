using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    // Offer write model, phase F0 (plan of 5 Dec 2026): additive only. Two new tables (the per-offer write state, removed with
    // its offer by ON DELETE CASCADE, and the shadow's measurement of where it parts from the running decision, without a
    // foreign key so it never stops a removal) and three nullable diagnostic columns on the send log (the desired versions a
    // line carried, the result the shadow folded). No existing row is touched.
    /// <inheritdoc />
    public partial class OfferWriteModelShadow : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "PriceDesiredVersion",
                schema: "integration",
                table: "price_stock_send_log",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ShadowResult",
                schema: "integration",
                table: "price_stock_send_log",
                type: "character varying(24)",
                maxLength: 24,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "StockDesiredVersion",
                schema: "integration",
                table: "price_stock_send_log",
                type: "bigint",
                nullable: true);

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

            migrationBuilder.CreateTable(
                name: "offer_write_states",
                schema: "inventory",
                columns: table => new
                {
                    OfferId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ConnectionId = table.Column<Guid>(type: "uuid", nullable: false),
                    VariantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Code = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    PlatformCode = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    StockMode = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false, defaultValue: "SEND"),
                    StockDesired = table.Column<decimal>(type: "numeric(19,4)", precision: 19, scale: 4, nullable: true),
                    StockDesiredVersion = table.Column<long>(type: "bigint", nullable: false),
                    StockSourceStamp = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    StockInFlightJobId = table.Column<Guid>(type: "uuid", nullable: true),
                    StockInFlightVersion = table.Column<long>(type: "bigint", nullable: true),
                    StockInFlightValue = table.Column<decimal>(type: "numeric(19,4)", precision: 19, scale: 4, nullable: true),
                    StockInFlightAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    StockInFlightPhase = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    StockConfirmed = table.Column<decimal>(type: "numeric(19,4)", precision: 19, scale: 4, nullable: true),
                    StockConfirmedState = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false, defaultValue: "NONE"),
                    StockConfirmedVersion = table.Column<long>(type: "bigint", nullable: true),
                    StockConfirmedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    StockConfirmedCode = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    StockSuppressedThrough = table.Column<long>(type: "bigint", nullable: true),
                    StockRefusedHash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    StockLastResult = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: true),
                    StockLastErrorCode = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    StockOverlapPending = table.Column<bool>(type: "boolean", nullable: false),
                    PriceDesiredSale = table.Column<decimal>(type: "numeric(19,4)", precision: 19, scale: 4, nullable: true),
                    PriceDesiredList = table.Column<decimal>(type: "numeric(19,4)", precision: 19, scale: 4, nullable: true),
                    PriceDesiredHash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    PriceKnown = table.Column<bool>(type: "boolean", nullable: false),
                    PriceDesiredVersion = table.Column<long>(type: "bigint", nullable: false),
                    PriceSourceStamp = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    PriceHoldReason = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: true),
                    PriceInFlightJobId = table.Column<Guid>(type: "uuid", nullable: true),
                    PriceInFlightVersion = table.Column<long>(type: "bigint", nullable: true),
                    PriceInFlightSale = table.Column<decimal>(type: "numeric(19,4)", precision: 19, scale: 4, nullable: true),
                    PriceInFlightList = table.Column<decimal>(type: "numeric(19,4)", precision: 19, scale: 4, nullable: true),
                    PriceInFlightAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    PriceInFlightPhase = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    PriceConfirmedSale = table.Column<decimal>(type: "numeric(19,4)", precision: 19, scale: 4, nullable: true),
                    PriceConfirmedList = table.Column<decimal>(type: "numeric(19,4)", precision: 19, scale: 4, nullable: true),
                    PriceConfirmedState = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false, defaultValue: "NONE"),
                    PriceConfirmedVersion = table.Column<long>(type: "bigint", nullable: true),
                    PriceConfirmedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    PriceConfirmedCode = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    PriceSuppressedThrough = table.Column<long>(type: "bigint", nullable: true),
                    PriceRefusedHash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    PriceLastResult = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: true),
                    PriceLastErrorCode = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    PriceOverlapPending = table.Column<bool>(type: "boolean", nullable: false),
                    ObservedStock = table.Column<decimal>(type: "numeric(19,4)", precision: 19, scale: 4, nullable: true),
                    ObservedSale = table.Column<decimal>(type: "numeric(19,4)", precision: 19, scale: 4, nullable: true),
                    ObservedList = table.Column<decimal>(type: "numeric(19,4)", precision: 19, scale: 4, nullable: true),
                    ObservedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ObservedRunId = table.Column<Guid>(type: "uuid", nullable: true),
                    NeedsSend = table.Column<bool>(type: "boolean", nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false, defaultValue: 1L),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_offer_write_states", x => x.OfferId);
                    table.ForeignKey(
                        name: "FK_offer_write_states_channel_offers_TenantId_OfferId",
                        columns: x => new { x.TenantId, x.OfferId },
                        principalSchema: "inventory",
                        principalTable: "channel_offers",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Cascade);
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

            migrationBuilder.CreateIndex(
                name: "IX_offer_write_states_in_flight",
                schema: "inventory",
                table: "offer_write_states",
                columns: new[] { "TenantId", "ConnectionId" },
                filter: "\"StockInFlightJobId\" IS NOT NULL OR \"PriceInFlightJobId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_offer_write_states_needs_send",
                schema: "inventory",
                table: "offer_write_states",
                columns: new[] { "TenantId", "ConnectionId", "VariantId" },
                filter: "\"NeedsSend\"");

            migrationBuilder.CreateIndex(
                name: "IX_offer_write_states_TenantId_ConnectionId_VariantId",
                schema: "inventory",
                table: "offer_write_states",
                columns: new[] { "TenantId", "ConnectionId", "VariantId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_offer_write_states_TenantId_OfferId",
                schema: "inventory",
                table: "offer_write_states",
                columns: new[] { "TenantId", "OfferId" });

            // The row is updated on every send step of its offer: room on the page keeps those updates HOT. A new, empty table,
            // so setting it takes no lock worth naming.
            migrationBuilder.Sql("""ALTER TABLE inventory.offer_write_states SET (fillfactor = 80);""");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "offer_write_shadow_diffs",
                schema: "integration");

            migrationBuilder.DropTable(
                name: "offer_write_states",
                schema: "inventory");

            migrationBuilder.DropColumn(
                name: "PriceDesiredVersion",
                schema: "integration",
                table: "price_stock_send_log");

            migrationBuilder.DropColumn(
                name: "ShadowResult",
                schema: "integration",
                table: "price_stock_send_log");

            migrationBuilder.DropColumn(
                name: "StockDesiredVersion",
                schema: "integration",
                table: "price_stock_send_log");
        }
    }
}
