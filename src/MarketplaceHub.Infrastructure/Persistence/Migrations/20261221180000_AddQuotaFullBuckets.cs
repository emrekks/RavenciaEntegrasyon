using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations;

// Second worker, gap G3: the quota buckets a worker copy found full, read by the other copies (QuotaFullBuckets), so quota-aware
// leasing holds a full bucket's background jobs on every copy, not only on the copy whose request waits (QuotaPressure is that
// copy's memory). One row per bucket and copy: Key the bucket (the limiter's key as the worker names it), Copy the worker copy
// (its host name, WorkerReplicas.Name), ExpiresAt the end of the record (renewed while the bucket stays full), ConnectionIds and
// JobTypes the connection + job type pairs that copy learned to use the bucket (ConnectionIds[i] goes with JobTypes[i]). Not in
// the EF model (raw SQL only, like job_quota_parks): no TenantId (a bucket is the marketplace account's, its pairs name
// connections). Written and read only with more than one worker copy (Worker:Replicas); the job retention deletes rows that ran
// out a day ago. Additive: a new empty table and its index, created in this migration's transaction; nothing existing is locked
// or rewritten, and no code that runs today names the table.
[DbContext(typeof(AppDbContext))]
[Migration("20261221180000_AddQuotaFullBuckets")]
public sealed class AddQuotaFullBuckets : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "quota_full_buckets",
            schema: "integration",
            columns: table => new
            {
                Key = table.Column<string>(type: "text", nullable: false),
                Copy = table.Column<string>(type: "text", nullable: false),
                ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                ConnectionIds = table.Column<Guid[]>(type: "uuid[]", nullable: false),
                JobTypes = table.Column<string[]>(type: "text[]", nullable: false)
            },
            constraints: table => table.PrimaryKey("PK_quota_full_buckets", x => new { x.Key, x.Copy }));
        migrationBuilder.CreateIndex(
            name: "IX_quota_full_buckets_ExpiresAt",
            schema: "integration",
            table: "quota_full_buckets",
            column: "ExpiresAt");
    }

    // Down drops the table: safe only while code older than this release runs. From it on the job retention's hourly purge names
    // the table with one copy too (JobRetentionService.PurgeAsync), and with more than one copy every copy writes and reads it.
    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropTable(name: "quota_full_buckets", schema: "integration");
}
