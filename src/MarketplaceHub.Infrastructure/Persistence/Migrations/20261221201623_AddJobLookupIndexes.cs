using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddJobLookupIndexes : Migration
    {
        // Three lookups on integration.jobs that read the whole table (live pg_stat_statements since 10 Dec 2026, read 21 Dec 2026;
        // 125,000 jobs, 11,400 blocks):
        // - IX_jobs_TenantId_JobType_EffectIdempotencyKey: the jobs of an external effect's idempotency keys
        //   (PriceInventoryEffectSupersession.SettleAsync, PublicationJobSupersession, the manual invoice delivery): 8,626 calls,
        //   19 ms each, a parallel sequential scan.
        // - IX_jobs_TenantId_JobType_JobDedupKey_prefix: a key prefix within job types (StartsWith on JobDedupKey: OrderReadStalls'
        //   activation imports, 6,310 calls at 21.8 ms; the full stock reconcile rounds, 1,343 calls at 23.2 ms). The unique
        //   (TenantId, JobType, JobDedupKey) index uses the database collation (en_US.utf8), on which LIKE 'prefix%' cannot become a
        //   range scan, so every such read went through all jobs of its types; the same columns with text_pattern_ops can (the
        //   pattern is a bound parameter, and Npgsql sends unnamed statements, so the planner sees its value).
        // - IX_jobs_TenantId_CorrelationId: the jobs of one correlation (JobDetailReader's related jobs, İşlem Takibi's job
        //   detail): 928 calls, 47 ms each.
        // Built CONCURRENTLY like AddPriceStockSendLogOfferIndex: jobs are written all the time and the previous API and Worker keep
        // running during the migration; CREATE INDEX CONCURRENTLY never blocks their reads or writes, so lock_timeout is lifted for
        // these statements while statement_timeout still bounds them. Each index is dropped first in case an interrupted run left an
        // INVALID one. Additive only: no row changes. Cost: a btree entry per index for each new job and for each update
        // that is not HOT (Status and AvailableAt are indexed, so about five entries per job per index: some 40 thousand a day per index on live);
        // on 21 Dec 2026's 125,000 jobs about 30 MB, 32 MB and 12 MB (the unique dedup index is 32 MB).
        private static readonly (string Name, string Columns)[] Indexes =
        [
            ("IX_jobs_TenantId_JobType_EffectIdempotencyKey", "\"TenantId\", \"JobType\", \"EffectIdempotencyKey\""),
            ("IX_jobs_TenantId_JobType_JobDedupKey_prefix", "\"TenantId\", \"JobType\", \"JobDedupKey\" text_pattern_ops"),
            ("IX_jobs_TenantId_CorrelationId", "\"TenantId\", \"CorrelationId\""),
        ];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("SET lock_timeout = 0", suppressTransaction: true);
            foreach (var (name, columns) in Indexes)
            {
                migrationBuilder.Sql($"DROP INDEX CONCURRENTLY IF EXISTS integration.\"{name}\"", suppressTransaction: true);
                migrationBuilder.Sql($"CREATE INDEX CONCURRENTLY \"{name}\" ON integration.jobs ({columns})", suppressTransaction: true);
            }
            migrationBuilder.Sql("RESET lock_timeout", suppressTransaction: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            foreach (var (name, _) in Indexes)
                migrationBuilder.Sql($"DROP INDEX CONCURRENTLY IF EXISTS integration.\"{name}\"", suppressTransaction: true);
        }
    }
}
