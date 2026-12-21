using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations;

// Second worker, slice A3: the parks for quota (JobLeaseService.ParkForQuotaAsync) every worker copy reads, not only the copy
// that parked the job (QuotaParking is that copy's memory). A table of its own rather than a column of integration.jobs: a new
// jobs column would change every contract golden that records a job row (some 425) for a value only the lease query reads.
// The table is not in the EF model (raw SQL only, like the lease query itself): no TenantId (a row names a job, whose tenant the
// lease reads), no foreign key (creating one would lock integration.jobs; a row outlives its park by at most a park, the next
// park deletes the ended ones). Written only with more than one worker copy (Worker:Replicas). Additive: a new empty table and
// its index, created in this migration's transaction; nothing existing is locked or rewritten.
[DbContext(typeof(AppDbContext))]
[Migration("20261221140000_AddJobQuotaParks")]
public sealed class AddJobQuotaParks : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "job_quota_parks",
            schema: "integration",
            columns: table => new
            {
                JobId = table.Column<Guid>(type: "uuid", nullable: false),
                ParkedUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table => table.PrimaryKey("PK_job_quota_parks", x => x.JobId));
        migrationBuilder.CreateIndex(
            name: "IX_job_quota_parks_ParkedUntil",
            schema: "integration",
            table: "job_quota_parks",
            column: "ParkedUntil");
    }

    // Down drops the table: safe only while code older than 46de1a376 runs. From that release on the lease query and the lane wait
    // query name the table even with one copy (the branch is constant false there, but PostgreSQL still resolves the table), so
    // every lease would fail without it.
    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropTable(name: "job_quota_parks", schema: "integration");
}
