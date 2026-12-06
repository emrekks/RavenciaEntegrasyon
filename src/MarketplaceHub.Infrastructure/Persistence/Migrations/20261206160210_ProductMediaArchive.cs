using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    // The picture archive, phase 1 (6 Dec 2026): additive only. One new, empty table (ops.file_asset_archives) with its
    // indexes, and one index on ops.file_assets (TenantId, Classification, Status) for the archive's per-tenant reads (3,151
    // rows on live: built in well under a second). No existing row is changed and nothing is backfilled here. The worker fills
    // the table at its own pace once ProductMediaArchive:Enabled is on (ProductMediaArchiveService). No foreign key to
    // ops.file_assets on purpose: an archive record must never keep a picture row alive (FileAssetReferences); records of a
    // removed picture go in the verification and in the API's hourly leftover sweep.
    /// <inheritdoc />
    public partial class ProductMediaArchive : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "file_asset_archives",
                schema: "ops",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    AssetRef = table.Column<Guid>(type: "uuid", nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    SourceUrl = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    ArchivePath = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    SizeBytes = table.Column<long>(type: "bigint", nullable: true),
                    Sha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    MimeType = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    Width = table.Column<int>(type: "integer", nullable: true),
                    Height = table.Column<int>(type: "integer", nullable: true),
                    FetchedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    SourceETag = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    SourceLastModified = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    FailureReason = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: true),
                    AttemptCount = table.Column<int>(type: "integer", nullable: false),
                    LastAttemptAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    NextAttemptAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastVerifiedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastSourceCheckAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    SourceGoneAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    SourceChangedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_file_asset_archives", x => x.Id);
                    table.CheckConstraint("ck_file_asset_archives_status", "\"Status\" IN ('ARCHIVED','FAILED','SOURCE_GONE','DAMAGED')");
                    table.ForeignKey(
                        name: "FK_file_asset_archives_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "iam",
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_file_assets_TenantId_Classification_Status",
                schema: "ops",
                table: "file_assets",
                columns: new[] { "TenantId", "Classification", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_file_asset_archives_TenantId_AssetRef_Version",
                schema: "ops",
                table: "file_asset_archives",
                columns: new[] { "TenantId", "AssetRef", "Version" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_file_asset_archives_TenantId_LastSourceCheckAt",
                schema: "ops",
                table: "file_asset_archives",
                columns: new[] { "TenantId", "LastSourceCheckAt" });

            migrationBuilder.CreateIndex(
                name: "IX_file_asset_archives_TenantId_LastVerifiedAt",
                schema: "ops",
                table: "file_asset_archives",
                columns: new[] { "TenantId", "LastVerifiedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_file_asset_archives_TenantId_Status_NextAttemptAt",
                schema: "ops",
                table: "file_asset_archives",
                columns: new[] { "TenantId", "Status", "NextAttemptAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "file_asset_archives",
                schema: "ops");

            migrationBuilder.DropIndex(
                name: "IX_file_assets_TenantId_Classification_Status",
                schema: "ops",
                table: "file_assets");
        }
    }
}
