using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddTenantReopenState : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "SendHeldSince",
                schema: "iam",
                table: "tenants",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "SendReleasedAt",
                schema: "iam",
                table: "tenants",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReopenState",
                schema: "integration",
                table: "platform_connections",
                type: "character varying(24)",
                maxLength: 24,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "SendHeldSince",
                schema: "iam",
                table: "tenants");

            migrationBuilder.DropColumn(
                name: "SendReleasedAt",
                schema: "iam",
                table: "tenants");

            migrationBuilder.DropColumn(
                name: "ReopenState",
                schema: "integration",
                table: "platform_connections");
        }
    }
}
