using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class JobSucceededFlowIndex : Migration
    {
        // A connection's later success of a job type, read by OpenJobFailures (every counter, the bell, the job retention)
        // and the issue sync. Built CONCURRENTLY as AddJobListAndAttemptIndexes: integration.jobs is written all the time
        // and the previous API and Worker keep running during the migration. Dropped first in case an interrupted run left
        // an INVALID one.
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("SET lock_timeout = 0", suppressTransaction: true);
            migrationBuilder.Sql(
                "DROP INDEX CONCURRENTLY IF EXISTS integration.\"IX_jobs_succeeded_flow\"",
                suppressTransaction: true);
            migrationBuilder.Sql(
                "CREATE INDEX CONCURRENTLY \"IX_jobs_succeeded_flow\" ON integration.jobs (\"TenantId\", \"ConnectionId\", \"JobType\", \"CompletedAt\") WHERE \"Status\" = 'SUCCEEDED'",
                suppressTransaction: true);
            migrationBuilder.Sql("RESET lock_timeout", suppressTransaction: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                "DROP INDEX CONCURRENTLY IF EXISTS integration.\"IX_jobs_succeeded_flow\"",
                suppressTransaction: true);
        }
    }
}
