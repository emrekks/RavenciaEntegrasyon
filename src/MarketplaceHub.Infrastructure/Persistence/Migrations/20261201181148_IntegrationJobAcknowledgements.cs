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

            // The dashboard's flow marks of the day before become marks of the failed jobs they covered
            // (JobAcknowledgementCarryOver). The old table stays, unread, until a later release drops it.
            migrationBuilder.Sql(JobAcknowledgementCarryOver.Sql());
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
