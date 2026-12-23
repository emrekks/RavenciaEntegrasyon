using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    // Step 2 of the removal of the Imports page (/imports). Step 1 ("L10-06: stop using the tables of the removed Imports page") must be live
    // first: until then the serving API and Worker read these tables while a deploy migrates. The page was never used, so the tables
    // are empty; a row in any of them stops the migration before anything is dropped. Down() recreates them empty.
    // Going back by hand to a release older than step 1 after this ran: recreate the tables first (what Down() does); that code still
    // deletes from them on a product or variant delete and on the resets, and fails without them.
    /// <inheritdoc />
    public partial class DropImportsPageTables : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // expand-contract: phase 2 of "L10-06: stop using the tables of the removed Imports page" (no migration; UnusedTablesTests held the tables)
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM catalog.import_sessions) OR EXISTS (SELECT 1 FROM catalog.import_staging_records)
                        OR EXISTS (SELECT 1 FROM catalog.import_match_candidates) OR EXISTS (SELECT 1 FROM catalog.import_decisions)
                        OR EXISTS (SELECT 1 FROM catalog.import_column_profiles) OR EXISTS (SELECT 1 FROM catalog.import_column_mappings)
                        OR EXISTS (SELECT 1 FROM catalog.field_provenance) THEN
                        RAISE EXCEPTION 'DropImportsPageTables: a table of the removed Imports page has rows; nothing was dropped.';
                    END IF;
                END $$;
                """);

            migrationBuilder.DropTable(
                name: "field_provenance",
                schema: "catalog");

            migrationBuilder.DropTable(
                name: "import_column_mappings",
                schema: "catalog");

            migrationBuilder.DropTable(
                name: "import_decisions",
                schema: "catalog");

            migrationBuilder.DropTable(
                name: "import_staging_records",
                schema: "catalog");

            migrationBuilder.DropTable(
                name: "import_column_profiles",
                schema: "catalog");

            migrationBuilder.DropTable(
                name: "import_match_candidates",
                schema: "catalog");

            migrationBuilder.DropTable(
                name: "import_sessions",
                schema: "catalog");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "field_provenance",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    AppliedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    FieldName = table.Column<string>(type: "character varying(96)", maxLength: 96, nullable: false),
                    ProductId = table.Column<Guid>(type: "uuid", nullable: false),
                    SessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    StagingRecordId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ValueHash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    VariantId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_field_provenance", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "import_column_profiles",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Name = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_import_column_profiles", x => x.Id);
                    table.UniqueConstraint("AK_import_column_profiles_TenantId_Id", x => new { x.TenantId, x.Id });
                });

            migrationBuilder.CreateTable(
                name: "import_match_candidates",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    MatchRule = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false),
                    ProductId = table.Column<Guid>(type: "uuid", nullable: true),
                    SafeSummary = table.Column<string>(type: "text", nullable: false),
                    SessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    StagingRecordId = table.Column<Guid>(type: "uuid", nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    VariantId = table.Column<Guid>(type: "uuid", nullable: true),
                    Version = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_import_match_candidates", x => x.Id);
                    table.UniqueConstraint("AK_import_match_candidates_TenantId_Id", x => new { x.TenantId, x.Id });
                });

            migrationBuilder.CreateTable(
                name: "import_sessions",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ColumnProfileId = table.Column<Guid>(type: "uuid", nullable: true),
                    ConnectionId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ErrorRows = table.Column<int>(type: "integer", nullable: false),
                    ReviewRows = table.Column<int>(type: "integer", nullable: false),
                    SourceAssetId = table.Column<Guid>(type: "uuid", nullable: true),
                    SourceType = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    TotalRows = table.Column<int>(type: "integer", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ValidRows = table.Column<int>(type: "integer", nullable: false),
                    VariantGroupKey = table.Column<string>(type: "text", nullable: true),
                    Version = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_import_sessions", x => x.Id);
                    table.UniqueConstraint("AK_import_sessions_TenantId_Id", x => new { x.TenantId, x.Id });
                });

            migrationBuilder.CreateTable(
                name: "import_column_mappings",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ProfileId = table.Column<Guid>(type: "uuid", nullable: false),
                    SortOrder = table.Column<int>(type: "integer", nullable: false),
                    SourceColumn = table.Column<string>(type: "text", nullable: false),
                    TargetField = table.Column<string>(type: "text", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_import_column_mappings", x => x.Id);
                    table.ForeignKey(
                        name: "FK_import_column_mappings_import_column_profiles_TenantId_Prof~",
                        columns: x => new { x.TenantId, x.ProfileId },
                        principalSchema: "catalog",
                        principalTable: "import_column_profiles",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "import_decisions",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    CandidateId = table.Column<Guid>(type: "uuid", nullable: false),
                    DecidedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Decision = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    LinkProductId = table.Column<Guid>(type: "uuid", nullable: true),
                    LinkVariantId = table.Column<Guid>(type: "uuid", nullable: true),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_import_decisions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_import_decisions_import_match_candidates_TenantId_Candidate~",
                        columns: x => new { x.TenantId, x.CandidateId },
                        principalSchema: "catalog",
                        principalTable: "import_match_candidates",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "import_staging_records",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    BarcodeNormalized = table.Column<string>(type: "text", nullable: true),
                    ExternalRecordId = table.Column<string>(type: "text", nullable: true),
                    RawJson = table.Column<string>(type: "text", nullable: false),
                    ReviewStatus = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    RowHash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    RowNumber = table.Column<int>(type: "integer", nullable: false),
                    SafeValuesJson = table.Column<string>(type: "text", nullable: false),
                    SessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    SkuNormalized = table.Column<string>(type: "text", nullable: true),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ValidationErrorsJson = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_import_staging_records", x => x.Id);
                    table.UniqueConstraint("AK_import_staging_records_TenantId_Id", x => new { x.TenantId, x.Id });
                    table.ForeignKey(
                        name: "FK_import_staging_records_import_sessions_TenantId_SessionId",
                        columns: x => new { x.TenantId, x.SessionId },
                        principalSchema: "catalog",
                        principalTable: "import_sessions",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_field_provenance_TenantId_SessionId_ProductId_VariantId_Fie~",
                schema: "catalog",
                table: "field_provenance",
                columns: new[] { "TenantId", "SessionId", "ProductId", "VariantId", "FieldName", "StagingRecordId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_import_column_mappings_TenantId_ProfileId_SourceColumn",
                schema: "catalog",
                table: "import_column_mappings",
                columns: new[] { "TenantId", "ProfileId", "SourceColumn" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_import_decisions_TenantId_CandidateId",
                schema: "catalog",
                table: "import_decisions",
                columns: new[] { "TenantId", "CandidateId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_import_match_candidates_TenantId_SessionId_StagingRecordId_~",
                schema: "catalog",
                table: "import_match_candidates",
                columns: new[] { "TenantId", "SessionId", "StagingRecordId", "VariantId" });

            migrationBuilder.CreateIndex(
                name: "IX_import_sessions_TenantId_Status",
                schema: "catalog",
                table: "import_sessions",
                columns: new[] { "TenantId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_import_staging_records_TenantId_SessionId_ExternalRecordId",
                schema: "catalog",
                table: "import_staging_records",
                columns: new[] { "TenantId", "SessionId", "ExternalRecordId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_import_staging_records_TenantId_SessionId_RowNumber",
                schema: "catalog",
                table: "import_staging_records",
                columns: new[] { "TenantId", "SessionId", "RowNumber" },
                unique: true);
        }
    }
}
