using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPriceStockSendLogOfferIndex : Migration
    {
        // A submit reads each line's previous values from the offer's own applied rows of the log (PriceStockSendLogRecorder.AddAsync:
        // TenantId, ConnectionId, OfferId = ANY(...), Result in two values, newest first). Without an OfferId index it read the
        // connection's whole log, about 19,000 rows, for every request (live 10 Dec 2026: 262 calls, 10 ms each, 754 blocks read).
        // Built CONCURRENTLY like AddProductVariantModelCodeIndex: the log is written all the time and the previous API and Worker
        // keep running during the migration, and CREATE INDEX CONCURRENTLY never blocks their reads or writes, so the migrate
        // session's lock_timeout is lifted for these statements while statement_timeout still bounds them. The index is dropped
        // first in case an earlier, interrupted run left an INVALID one. Additive only: no row changes. Cost of one more index:
        // one more btree entry (about 70 bytes) per row the log gets, which is a few thousand rows a day, and 10 to 16 MB on the
        // 116,000 rows of 10 Dec 2026.
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("SET lock_timeout = 0", suppressTransaction: true);
            migrationBuilder.Sql(
                "DROP INDEX CONCURRENTLY IF EXISTS integration.\"IX_price_stock_send_log_TenantId_ConnectionId_OfferId_CreatedAt\"",
                suppressTransaction: true);
            migrationBuilder.Sql(
                "CREATE INDEX CONCURRENTLY \"IX_price_stock_send_log_TenantId_ConnectionId_OfferId_CreatedAt\" ON integration.price_stock_send_log (\"TenantId\", \"ConnectionId\", \"OfferId\", \"CreatedAt\" DESC)",
                suppressTransaction: true);
            migrationBuilder.Sql("RESET lock_timeout", suppressTransaction: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                "DROP INDEX CONCURRENTLY IF EXISTS integration.\"IX_price_stock_send_log_TenantId_ConnectionId_OfferId_CreatedAt\"",
                suppressTransaction: true);
        }
    }
}
