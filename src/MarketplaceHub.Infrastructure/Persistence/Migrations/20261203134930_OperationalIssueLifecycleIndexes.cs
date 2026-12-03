using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class OperationalIssueLifecycleIndexes : Migration
    {
        // The indexes the model of OperationalIssueLifecycle adds, built CONCURRENTLY as AddJobListAndAttemptIndexes:
        // integration.jobs and ops.operational_issues are written all the time and the previous API and Worker keep running
        // during the migration. Each is dropped first in case an interrupted run left an INVALID one.
        // - IX_jobs_succeeded_flow: a connection's later success of a job type (OpenJobFailures, the matrix, the issue sync).
        // - IX_operational_issues_TenantId_ConnectionId_Kind_Status: a connection's problem records by kind.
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
            migrationBuilder.Sql(
                "DROP INDEX CONCURRENTLY IF EXISTS ops.\"IX_operational_issues_TenantId_ConnectionId_Kind_Status\"",
                suppressTransaction: true);
            migrationBuilder.Sql(
                "CREATE INDEX CONCURRENTLY \"IX_operational_issues_TenantId_ConnectionId_Kind_Status\" ON ops.operational_issues (\"TenantId\", \"ConnectionId\", \"Kind\", \"Status\")",
                suppressTransaction: true);
            migrationBuilder.Sql("RESET lock_timeout", suppressTransaction: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                "DROP INDEX CONCURRENTLY IF EXISTS ops.\"IX_operational_issues_TenantId_ConnectionId_Kind_Status\"",
                suppressTransaction: true);
            migrationBuilder.Sql(
                "DROP INDEX CONCURRENTLY IF EXISTS integration.\"IX_jobs_succeeded_flow\"",
                suppressTransaction: true);
        }
    }
}
