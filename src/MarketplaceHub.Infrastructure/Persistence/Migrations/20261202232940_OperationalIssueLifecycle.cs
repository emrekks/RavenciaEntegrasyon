using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class OperationalIssueLifecycle : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "AcknowledgedAt",
                schema: "ops",
                table: "operational_issues",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AcknowledgedByName",
                schema: "ops",
                table: "operational_issues",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "AcknowledgedByUserId",
                schema: "ops",
                table: "operational_issues",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ConnectionId",
                schema: "ops",
                table: "operational_issues",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Kind",
                schema: "ops",
                table: "operational_issues",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "LastJobId",
                schema: "ops",
                table: "operational_issues",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ReopenedAt",
                schema: "ops",
                table: "operational_issues",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ResolutionKind",
                schema: "ops",
                table: "operational_issues",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Subject",
                schema: "ops",
                table: "operational_issues",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_operational_issues_TenantId_ConnectionId_Kind_Status",
                schema: "ops",
                table: "operational_issues",
                columns: new[] { "TenantId", "ConnectionId", "Kind", "Status" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_operational_issues_TenantId_ConnectionId_Kind_Status",
                schema: "ops",
                table: "operational_issues");

            migrationBuilder.DropColumn(
                name: "AcknowledgedAt",
                schema: "ops",
                table: "operational_issues");

            migrationBuilder.DropColumn(
                name: "AcknowledgedByName",
                schema: "ops",
                table: "operational_issues");

            migrationBuilder.DropColumn(
                name: "AcknowledgedByUserId",
                schema: "ops",
                table: "operational_issues");

            migrationBuilder.DropColumn(
                name: "ConnectionId",
                schema: "ops",
                table: "operational_issues");

            migrationBuilder.DropColumn(
                name: "Kind",
                schema: "ops",
                table: "operational_issues");

            migrationBuilder.DropColumn(
                name: "LastJobId",
                schema: "ops",
                table: "operational_issues");

            migrationBuilder.DropColumn(
                name: "ReopenedAt",
                schema: "ops",
                table: "operational_issues");

            migrationBuilder.DropColumn(
                name: "ResolutionKind",
                schema: "ops",
                table: "operational_issues");

            migrationBuilder.DropColumn(
                name: "Subject",
                schema: "ops",
                table: "operational_issues");
        }
    }
}
