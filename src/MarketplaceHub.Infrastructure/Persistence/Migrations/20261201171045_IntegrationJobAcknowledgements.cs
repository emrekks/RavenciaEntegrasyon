using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class IntegrationJobAcknowledgements : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "job_acknowledgements",
                schema: "integration",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    JobId = table.Column<Guid>(type: "uuid", nullable: false),
                    AcknowledgedByUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    AcknowledgedByName = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: true),
                    AcknowledgedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_job_acknowledgements", x => x.Id);
                    table.ForeignKey(
                        name: "FK_job_acknowledgements_jobs_JobId",
                        column: x => x.JobId,
                        principalSchema: "integration",
                        principalTable: "jobs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_job_acknowledgements_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "iam",
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_job_acknowledgements_JobId",
                schema: "integration",
                table: "job_acknowledgements",
                column: "JobId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_job_acknowledgements_TenantId",
                schema: "integration",
                table: "job_acknowledgements",
                column: "TenantId");

            // The owner's dashboard marks of the day before (integration.failure_acknowledgements: a connection's flow seen up
            // to a time; one row on live at release) become marks of the failed jobs they covered, so nothing he marked turns
            // red again. The flows' job types are the matrix's when the migration runs (on a new database the old table is empty).
            // The old table stays, unread, until a later release drops it.
            var flows = string.Join(", ", DashboardIntegrationMatrix.Kinds.SelectMany(kind => kind.JobTypes.Select(type => $"('{kind.Key}', '{type}')")));
            migrationBuilder.Sql($"""
                INSERT INTO integration.job_acknowledgements ("Id", "TenantId", "JobId", "AcknowledgedByUserId", "AcknowledgedByName", "AcknowledgedAt")
                SELECT DISTINCT ON (job."Id") gen_random_uuid(), job."TenantId", job."Id", mark."AcknowledgedByUserId", mark."AcknowledgedByName", mark."AcknowledgedAt"
                FROM integration.failure_acknowledgements mark
                JOIN (VALUES {flows}) AS flow(key, job_type) ON flow.key = mark."Flow"
                JOIN integration.jobs job ON job."TenantId" = mark."TenantId" AND job."ConnectionId" = mark."ConnectionId" AND job."JobType" = flow.job_type
                WHERE job."Status" IN ('DEAD', 'MANUAL_REVIEW', 'BLOCKED') AND coalesce(job."CompletedAt", job."CreatedAt") <= mark."AcknowledgedUpTo"
                ORDER BY job."Id", mark."AcknowledgedAt" DESC
                ON CONFLICT DO NOTHING;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "job_acknowledgements",
                schema: "integration");
        }
    }
}
