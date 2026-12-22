using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    // Step 2 of the APNs key's move to the installation (ApnsKey). Step 1 ("Read the APNs key from the installation's configuration") must be
    // live first: until then the serving API and Worker read this table while a deploy migrates. The rows, if any, were keys that nothing
    // reads any more. Down() recreates the table EMPTY as AddPushNotifications made it.
    /// <inheritdoc />
    public partial class DropPushApnsCredentials : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // expand-contract: phase 2 of "Read the APNs key from the installation's configuration" (no migration; UnusedTablesTests held the table)
            migrationBuilder.Sql("DROP TABLE IF EXISTS ops.push_apns_credentials;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "push_apns_credentials",
                schema: "ops",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    KeyId = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    TeamId = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    ProtectedPrivateKey = table.Column<string>(type: "character varying(4096)", maxLength: 4096, nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_push_apns_credentials", x => x.TenantId);
                    table.ForeignKey(
                        name: "FK_push_apns_credentials_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "iam",
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });
        }
    }
}
