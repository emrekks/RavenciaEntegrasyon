using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class PerformanceAuditIndexes : Migration
    {
        // Audit 6 Dec 2026, performance package.
        // PRF-004: the hourly send-log repair (PriceStockSendLogRepair) asks every tenant's rows for Result = 'SUBMITTED'
        // older than ten minutes; no index fitted, so each pass read the whole table (101,561 rows, Parallel Seq Scan,
        // 23.5 ms on live, linear in the table). The partial index holds only the open rows (0 on live), so the pass
        // reads an almost empty index. It is in the model (AppDbContext, HasFilter).
        // PRF-016: the marketplace comparison ties each read listing to a link by its codes trimmed and upper-cased
        // (MarketplaceComparisonJob.LinksByCode: Npgsql writes Trim().ToUpper() as upper(btrim(column, E' \t\n\r')) = ANY(@codes)
        // on ExternalId, ExternalSku and ExternalBarcode; ComparisonLinkLookupSqlTests holds the two in step); a function of
        // the column could use no index, so every page read all of the connection's links
        // (live: 3,855 rows filtered for 30 codes, 4.1 ms a page). Expression indexes give the planner the three keys.
        // EF Core cannot model expression indexes: they live here only (dropped in Down), the model does not know them.
        // All built CONCURRENTLY like AddProductVariantModelCodeIndex: the previous API and Worker keep writing during the
        // migration and CREATE INDEX CONCURRENTLY blocks neither reads nor writes, so the migrate session's lock_timeout is
        // lifted for these statements while statement_timeout still bounds them (live: 101k and 19k rows, well under a
        // second each). Each index is dropped first in case an interrupted run left an INVALID one. Additive only.
        private static readonly (string Name, string Create)[] Indexes =
        [
            ("integration.\"IX_price_stock_send_log_Submitted_CreatedAt_Id\"",
                "CREATE INDEX CONCURRENTLY \"IX_price_stock_send_log_Submitted_CreatedAt_Id\" ON integration.price_stock_send_log (\"CreatedAt\", \"Id\") WHERE \"Result\" = 'SUBMITTED'"),
            ("catalog.\"IX_marketplace_variant_links_ExternalIdKey\"",
                "CREATE INDEX CONCURRENTLY \"IX_marketplace_variant_links_ExternalIdKey\" ON catalog.marketplace_variant_links (\"TenantId\", \"ConnectionId\", upper(btrim(\"ExternalId\", E' \\t\\n\\r')))"),
            ("catalog.\"IX_marketplace_variant_links_ExternalSkuKey\"",
                "CREATE INDEX CONCURRENTLY \"IX_marketplace_variant_links_ExternalSkuKey\" ON catalog.marketplace_variant_links (\"TenantId\", \"ConnectionId\", upper(btrim(\"ExternalSku\", E' \\t\\n\\r'))) WHERE \"ExternalSku\" IS NOT NULL"),
            ("catalog.\"IX_marketplace_variant_links_ExternalBarcodeKey\"",
                "CREATE INDEX CONCURRENTLY \"IX_marketplace_variant_links_ExternalBarcodeKey\" ON catalog.marketplace_variant_links (\"TenantId\", \"ConnectionId\", upper(btrim(\"ExternalBarcode\", E' \\t\\n\\r'))) WHERE \"ExternalBarcode\" IS NOT NULL"),
        ];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("SET lock_timeout = 0", suppressTransaction: true);
            foreach (var (name, create) in Indexes)
            {
                migrationBuilder.Sql($"DROP INDEX CONCURRENTLY IF EXISTS {name}", suppressTransaction: true);
                migrationBuilder.Sql(create, suppressTransaction: true);
            }
            migrationBuilder.Sql("RESET lock_timeout", suppressTransaction: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            foreach (var (name, _) in Indexes)
                migrationBuilder.Sql($"DROP INDEX CONCURRENTLY IF EXISTS {name}", suppressTransaction: true);
        }
    }
}
