using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSharedReferenceStore : Migration
    {
        // ARC-010 / PRF-005, phase 1: the shared reference store (SharedReferenceModels), two NEW tables and their keys only.
        // Additive: no existing table, column, index or row is touched, so the lock is taken on the new, empty tables alone
        // (CREATE TABLE / CREATE INDEX on a table this migration creates: milliseconds, nothing else waits). The rows arrive
        // with the reference reads once References:SharedStore:Writes is turned on (off by default), not here. Expected size
        // once every list of today is copied
        // (live 14 Dec 2026, ~1.0M per-connection rows, 436 MB heap): about the same heap without the three uuid columns
        // (~380-400 MB) plus the (ListId, ExternalId) primary key (~60-80 MB); no brand search index yet (phase 3, after EXPLAIN).
        // Down drops the two tables (nothing else reads them in this phase).
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "shared_reference_lists",
                schema: "integration",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    PlatformCode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Environment = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    Region = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    ResourceType = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ScopeExternalId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    ContentHash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ItemCount = table.Column<int>(type: "integer", nullable: false),
                    SourceVersion = table.Column<string>(type: "text", nullable: false),
                    FetchedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_shared_reference_lists", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "shared_reference_items",
                schema: "integration",
                columns: table => new
                {
                    ListId = table.Column<Guid>(type: "uuid", nullable: false),
                    ExternalId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    ParentExternalId = table.Column<string>(type: "text", nullable: true),
                    Name = table.Column<string>(type: "text", nullable: false),
                    NormalizedName = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: false),
                    Path = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                    Depth = table.Column<int>(type: "integer", nullable: false),
                    IsLeaf = table.Column<bool>(type: "boolean", nullable: false),
                    IsActive = table.Column<bool>(type: "boolean", nullable: false),
                    IsRequired = table.Column<bool>(type: "boolean", nullable: true),
                    AllowsCustomValue = table.Column<bool>(type: "boolean", nullable: true),
                    AllowsMultipleValues = table.Column<bool>(type: "boolean", nullable: true),
                    PayloadHash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    SortOrder = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_shared_reference_items", x => new { x.ListId, x.ExternalId });
                    table.ForeignKey(
                        name: "FK_shared_reference_items_shared_reference_lists_ListId",
                        column: x => x.ListId,
                        principalSchema: "integration",
                        principalTable: "shared_reference_lists",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_shared_reference_lists_key",
                schema: "integration",
                table: "shared_reference_lists",
                columns: new[] { "PlatformCode", "Environment", "Region", "ResourceType", "ScopeExternalId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "shared_reference_items",
                schema: "integration");

            migrationBuilder.DropTable(
                name: "shared_reference_lists",
                schema: "integration");
        }
    }
}
