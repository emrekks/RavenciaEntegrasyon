using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    // Step 2 of the removal of nine empty tables. Step 1 ("Stop using five more empty tables: the next release drops them", and "63-2, L20-N"
    // for the other four) must be live first: until then the serving API and Worker still delete from five of them on a product or variant
    // delete, a connection's reset or deletion and the hourly cleanup, and an import writes one, while a deploy migrates. The code of step 1
    // names them only in its model and its reset list: a reset reads which tables exist, and Ayarlar › Veri counts none of the nine.
    // The tables are locked, then checked: a row in any of them stops the migration before anything is dropped. Nothing cascades: an object
    // that depends on one of them stops it too. Down() recreates them empty.
    // DROP TABLE also takes an ACCESS EXCLUSIVE lock on every table a foreign key of the dropped one points at (tenants, connections, variants,
    // locations, listing profiles), and the panel's reads queue behind a lock that waits. So a lock is waited for 2 seconds here, not
    // DatabaseMigrator's 15: the migration then fails whole (55P03) and DatabaseMigrator tries again, 20 seconds later and four times in all.
    /// <inheritdoc />
    public partial class DropUnusedEmptyTables : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // expand-contract: phase 2 of "Stop using five more empty tables: the next release drops them" (no migration; UnusedTablesTests held the tables)
            migrationBuilder.Sql("""
                SET LOCAL lock_timeout = '2s';
                LOCK TABLE catalog.channel_media_order, catalog.external_identifier_aliases, catalog.channel_listing_attributes, sales.cargo_provider_mappings,
                    inventory.connection_location_mappings, inventory.channel_inventory_observations, dashboard.revenue_daily, dashboard.low_stock, dashboard.sync_status
                    IN ACCESS EXCLUSIVE MODE;
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM catalog.channel_media_order) OR EXISTS (SELECT 1 FROM catalog.external_identifier_aliases)
                        OR EXISTS (SELECT 1 FROM catalog.channel_listing_attributes) OR EXISTS (SELECT 1 FROM sales.cargo_provider_mappings)
                        OR EXISTS (SELECT 1 FROM inventory.connection_location_mappings) OR EXISTS (SELECT 1 FROM inventory.channel_inventory_observations)
                        OR EXISTS (SELECT 1 FROM dashboard.revenue_daily) OR EXISTS (SELECT 1 FROM dashboard.low_stock)
                        OR EXISTS (SELECT 1 FROM dashboard.sync_status) THEN
                        RAISE EXCEPTION 'DropUnusedEmptyTables: a table to be dropped has rows; nothing was dropped.';
                    END IF;
                END $$;
                """);

            migrationBuilder.DropTable(
                name: "cargo_provider_mappings",
                schema: "sales");

            migrationBuilder.DropTable(
                name: "channel_inventory_observations",
                schema: "inventory");

            migrationBuilder.DropTable(
                name: "channel_listing_attributes",
                schema: "catalog");

            migrationBuilder.DropTable(
                name: "channel_media_order",
                schema: "catalog");

            migrationBuilder.DropTable(
                name: "connection_location_mappings",
                schema: "inventory");

            migrationBuilder.DropTable(
                name: "external_identifier_aliases",
                schema: "catalog");

            migrationBuilder.DropTable(
                name: "low_stock",
                schema: "dashboard");

            migrationBuilder.DropTable(
                name: "revenue_daily",
                schema: "dashboard");

            migrationBuilder.DropTable(
                name: "sync_status",
                schema: "dashboard");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "cargo_provider_mappings",
                schema: "sales",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ConnectionId = table.Column<Guid>(type: "uuid", nullable: false),
                    ExternalProviderId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    ExternalProviderName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    LocalProviderCode = table.Column<string>(type: "character varying(96)", maxLength: 96, nullable: false),
                    Status = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    VerifiedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Version = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_cargo_provider_mappings", x => x.Id);
                    table.ForeignKey(
                        name: "FK_cargo_provider_mappings_platform_connections_TenantId_Conne~",
                        columns: x => new { x.TenantId, x.ConnectionId },
                        principalSchema: "integration",
                        principalTable: "platform_connections",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "channel_inventory_observations",
                schema: "inventory",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ConnectionId = table.Column<Guid>(type: "uuid", nullable: false),
                    ExternalLocationId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    LocationId = table.Column<Guid>(type: "uuid", nullable: true),
                    ObservedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Quantity = table.Column<decimal>(type: "numeric(19,4)", precision: 19, scale: 4, nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    VariantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_channel_inventory_observations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_channel_inventory_observations_inventory_locations_TenantId~",
                        columns: x => new { x.TenantId, x.LocationId },
                        principalSchema: "inventory",
                        principalTable: "inventory_locations",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_channel_inventory_observations_product_variants_TenantId_Va~",
                        columns: x => new { x.TenantId, x.VariantId },
                        principalSchema: "catalog",
                        principalTable: "product_variants",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "channel_listing_attributes",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    AttributeId = table.Column<Guid>(type: "uuid", nullable: false),
                    CustomValue = table.Column<string>(type: "text", nullable: true),
                    ExternalAttributeId = table.Column<string>(type: "text", nullable: true),
                    ExternalValueId = table.Column<string>(type: "text", nullable: true),
                    ProfileId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_channel_listing_attributes", x => x.Id);
                    table.ForeignKey(
                        name: "FK_channel_listing_attributes_channel_listing_profiles_TenantI~",
                        columns: x => new { x.TenantId, x.ProfileId },
                        principalSchema: "catalog",
                        principalTable: "channel_listing_profiles",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "channel_media_order",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    MediaId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProfileId = table.Column<Guid>(type: "uuid", nullable: false),
                    SortOrder = table.Column<int>(type: "integer", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_channel_media_order", x => x.Id);
                    table.ForeignKey(
                        name: "FK_channel_media_order_channel_listing_profiles_TenantId_Profi~",
                        columns: x => new { x.TenantId, x.ProfileId },
                        principalSchema: "catalog",
                        principalTable: "channel_listing_profiles",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "connection_location_mappings",
                schema: "inventory",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ConnectionId = table.Column<Guid>(type: "uuid", nullable: false),
                    ExternalLocationId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    LocationId = table.Column<Guid>(type: "uuid", nullable: false),
                    Status = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_connection_location_mappings", x => x.Id);
                    table.ForeignKey(
                        name: "FK_connection_location_mappings_inventory_locations_TenantId_L~",
                        columns: x => new { x.TenantId, x.LocationId },
                        principalSchema: "inventory",
                        principalTable: "inventory_locations",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "external_identifier_aliases",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ConnectionId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    EntityType = table.Column<string>(type: "text", nullable: false),
                    ExternalId = table.Column<string>(type: "text", nullable: false),
                    LocalId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_external_identifier_aliases", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "low_stock",
                schema: "dashboard",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProductId = table.Column<Guid>(type: "uuid", nullable: false),
                    PrimaryImageUrl = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    Title = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    TotalStock = table.Column<decimal>(type: "numeric", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_low_stock", x => new { x.TenantId, x.ProductId });
                    table.ForeignKey(
                        name: "FK_low_stock_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "iam",
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "revenue_daily",
                schema: "dashboard",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Day = table.Column<DateTime>(type: "date", nullable: false),
                    PlatformName = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    Currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                    Amount = table.Column<decimal>(type: "numeric", nullable: false),
                    OrderCount = table.Column<int>(type: "integer", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_revenue_daily", x => new { x.TenantId, x.Day, x.PlatformName, x.Currency });
                    table.ForeignKey(
                        name: "FK_revenue_daily_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "iam",
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "sync_status",
                schema: "dashboard",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ResourceType = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false),
                    DisplayName = table.Column<string>(type: "character varying(96)", maxLength: 96, nullable: false),
                    Kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    LastAttemptAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastErrorCode = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    LastSuccessAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_sync_status", x => new { x.TenantId, x.ResourceType });
                    table.ForeignKey(
                        name: "FK_sync_status_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "iam",
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_cargo_provider_mappings_TenantId_ConnectionId_ExternalProvi~",
                schema: "sales",
                table: "cargo_provider_mappings",
                columns: new[] { "TenantId", "ConnectionId", "ExternalProviderId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_channel_inventory_observations_TenantId_ConnectionId_Observ~",
                schema: "inventory",
                table: "channel_inventory_observations",
                columns: new[] { "TenantId", "ConnectionId", "ObservedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_channel_inventory_observations_TenantId_ConnectionId_Varian~",
                schema: "inventory",
                table: "channel_inventory_observations",
                columns: new[] { "TenantId", "ConnectionId", "VariantId", "ExternalLocationId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_channel_inventory_observations_TenantId_LocationId",
                schema: "inventory",
                table: "channel_inventory_observations",
                columns: new[] { "TenantId", "LocationId" });

            migrationBuilder.CreateIndex(
                name: "IX_channel_inventory_observations_TenantId_VariantId",
                schema: "inventory",
                table: "channel_inventory_observations",
                columns: new[] { "TenantId", "VariantId" });

            migrationBuilder.CreateIndex(
                name: "IX_channel_listing_attributes_TenantId_ProfileId_AttributeId",
                schema: "catalog",
                table: "channel_listing_attributes",
                columns: new[] { "TenantId", "ProfileId", "AttributeId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_channel_media_order_TenantId_ProfileId_MediaId_SortOrder",
                schema: "catalog",
                table: "channel_media_order",
                columns: new[] { "TenantId", "ProfileId", "MediaId", "SortOrder" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_connection_location_mappings_TenantId_ConnectionId_External~",
                schema: "inventory",
                table: "connection_location_mappings",
                columns: new[] { "TenantId", "ConnectionId", "ExternalLocationId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_connection_location_mappings_TenantId_ConnectionId_Location~",
                schema: "inventory",
                table: "connection_location_mappings",
                columns: new[] { "TenantId", "ConnectionId", "LocationId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_connection_location_mappings_TenantId_LocationId",
                schema: "inventory",
                table: "connection_location_mappings",
                columns: new[] { "TenantId", "LocationId" });

            migrationBuilder.CreateIndex(
                name: "IX_external_identifier_aliases_TenantId_ConnectionId_EntityTyp~",
                schema: "catalog",
                table: "external_identifier_aliases",
                columns: new[] { "TenantId", "ConnectionId", "EntityType", "ExternalId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_low_stock_TenantId_TotalStock",
                schema: "dashboard",
                table: "low_stock",
                columns: new[] { "TenantId", "TotalStock" });

            migrationBuilder.CreateIndex(
                name: "IX_revenue_daily_TenantId_Day",
                schema: "dashboard",
                table: "revenue_daily",
                columns: new[] { "TenantId", "Day" });
        }
    }
}
