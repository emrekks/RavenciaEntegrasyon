using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ProductMediaArchiveFileAssetIndex : Migration
    {
        // The picture archive's per-tenant reads of ops.file_assets (the scheduler's "has linked pictures", the due and summary
        // queries) filter by TenantId, Classification and Status. Built CONCURRENTLY like AddProductVariantModelCodeIndex: the
        // previous API and Worker keep writing file rows during the migration, and CREATE INDEX CONCURRENTLY never blocks their
        // reads or writes, so the migrate session's lock_timeout is lifted for these statements while statement_timeout still
        // bounds them (3,151 rows on live, built in well under a second). The index is dropped first in case an earlier,
        // interrupted run left an INVALID one. Additive only: no row changes.
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("SET lock_timeout = 0", suppressTransaction: true);
            migrationBuilder.Sql(
                "DROP INDEX CONCURRENTLY IF EXISTS ops.\"IX_file_assets_TenantId_Classification_Status\"",
                suppressTransaction: true);
            migrationBuilder.Sql(
                "CREATE INDEX CONCURRENTLY \"IX_file_assets_TenantId_Classification_Status\" ON ops.file_assets (\"TenantId\", \"Classification\", \"Status\")",
                suppressTransaction: true);
            migrationBuilder.Sql("RESET lock_timeout", suppressTransaction: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                "DROP INDEX CONCURRENTLY IF EXISTS ops.\"IX_file_assets_TenantId_Classification_Status\"",
                suppressTransaction: true);
        }
    }
}
