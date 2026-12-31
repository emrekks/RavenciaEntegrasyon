using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddConnectionOpening : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ConnectedAt",
                schema: "integration",
                table: "platform_connections",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "FirstSendAt",
                schema: "integration",
                table: "platform_connections",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FirstSendState",
                schema: "integration",
                table: "platform_connections",
                type: "character varying(24)",
                maxLength: 24,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "OpeningState",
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
                name: "ConnectedAt",
                schema: "integration",
                table: "platform_connections");

            migrationBuilder.DropColumn(
                name: "FirstSendAt",
                schema: "integration",
                table: "platform_connections");

            migrationBuilder.DropColumn(
                name: "FirstSendState",
                schema: "integration",
                table: "platform_connections");

            migrationBuilder.DropColumn(
                name: "OpeningState",
                schema: "integration",
                table: "platform_connections");
        }
    }
}
