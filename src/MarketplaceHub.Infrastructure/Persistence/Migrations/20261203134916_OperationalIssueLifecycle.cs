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

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "AcknowledgedStateAt",
                schema: "ops",
                table: "operational_issues",
                type: "timestamp with time zone",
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

            migrationBuilder.AddColumn<uint>(
                name: "xmin",
                schema: "ops",
                table: "operational_issues",
                type: "xid",
                rowVersion: true,
                nullable: false,
                defaultValue: 0u);

            // xmin is PostgreSQL's own system column (the concurrency token): Npgsql writes no DDL for it. The model's two new
            // indexes are built CONCURRENTLY by the next migration, OperationalIssueLifecycleIndexes.
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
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
                name: "AcknowledgedStateAt",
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

            migrationBuilder.DropColumn(
                name: "xmin",
                schema: "ops",
                table: "operational_issues");
        }
    }
}
